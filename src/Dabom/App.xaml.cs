using Dabom.Library;
using Dabom.Diagnostics;
using Dabom.Main;
using Dabom.Metadata;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Dabom;

public partial class App : Application
{
    private readonly HttpClient _httpClient = new();
    private readonly CancellationTokenSource _lifetime = new();
    private ActivityLog? _log;

    protected override async void OnStartup(StartupEventArgs e)
    {
        var dataRoot = System.IO.Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "Dabom");
        using var operation = StartDiagnostics(dataRoot);
        base.OnStartup(e);
        var store = new LibraryStore(dataRoot, log: _log);
        var data = await store.LoadAsync(CancellationToken.None);
        var warning = store.LoadWarning;

        var localAppData = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        var tmdb = new TmdbMetadataProvider(
            _httpClient,
            () => LocalEnvironment.ReadFromLocalApplicationData(
                localAppData,
                "DABOM_TMDB_ACCESS_TOKEN")) { Log = _log };
        var ratings = new OmdbRatingsClient(
            _httpClient,
            () => LocalEnvironment.ReadFromLocalApplicationData(
                localAppData,
                "DABOM_OMDB_API_KEY")) { Log = _log };
        var enrichment = new MetadataEnrichmentService(
            new MediaFilenameParser(),
            [tmdb],
            store,
            _httpClient,
            ratings);
        var viewModel = new MainViewModel(
            store,
            new LibraryScanner(),
            enrichment,
            data,
            _lifetime.Token,
            MediaInfoTagReader.TryRead);
        var window = new MainWindow { DataContext = viewModel };
        MainWindow = window;
        SetWindowTaskbarIdentity(new WindowInteropHelper(window).EnsureHandle());
        window.Show();
        await viewModel.InitializeAsync(warning);
        operation.Complete();
    }

    internal ActivityLog.Operation StartDiagnostics(string dataRoot)
    {
        _log = new ActivityLog(System.IO.Path.Combine(dataRoot, "logs"));
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        return _log.Begin(LogAction.AppStart);
    }

    internal static void SetWindowTaskbarIdentity(nint windowHandle)
    {
        var interfaceId = typeof(IPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(
            windowHandle,
            ref interfaceId,
            out var propertyStore));
        try
        {
            SetWindowStringProperty(
                propertyStore,
                3,
                $"{Environment.ProcessPath},0");
            SetWindowStringProperty(propertyStore, 5, "Dabom.Dabom");
        }
        finally
        {
            Marshal.ReleaseComObject(propertyStore);
        }
    }

    private static void SetWindowStringProperty(
        IPropertyStore propertyStore,
        uint propertyId,
        string propertyValue)
    {
        var key = new PropertyKey
        {
            FormatId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
            PropertyId = propertyId
        };
        var value = new PropVariant
        {
            VariantType = 31,
            PointerValue = Marshal.StringToCoTaskMemUni(propertyValue)
        };
        try
        {
            Marshal.ThrowExceptionForHR(propertyStore.SetValue(ref key, ref value));
            Marshal.ThrowExceptionForHR(propertyStore.Commit());
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            using var operation = _log?.Begin(LogAction.AppExit);
            _lifetime.Cancel();
            _httpClient.Dispose();
            base.OnExit(e);
            operation?.Complete();
        }
        finally
        {
            DispatcherUnhandledException -= OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            _log?.Dispose();
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) =>
        RecordUnhandledException(e.Exception);

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception error) RecordUnhandledException(error);
        if (e.IsTerminating) _log?.Dispose();
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e) =>
        RecordUnhandledException(e.Exception);

    private void RecordUnhandledException(Exception error)
    {
        using var operation = _log?.Begin(LogAction.UnhandledException);
        operation?.Fail(error);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        internal Guid FormatId;
        internal uint PropertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] internal ushort VariantType;
        [FieldOffset(8)] internal nint PointerValue;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", PreserveSig = true)]
    private static extern int SHGetPropertyStoreForWindow(
        nint windowHandle,
        ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore propertyStore);

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int PropVariantClear(ref PropVariant value);
}
