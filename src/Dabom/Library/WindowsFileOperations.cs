using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Dabom.Library;

internal enum FileIdentityKind
{
    Extended128,
    Basic64
}

internal sealed record FileIdentity(
    ulong VolumeSerialNumber,
    ulong FileIdLow,
    ulong FileIdHigh,
    FileIdentityKind Kind = FileIdentityKind.Extended128);

internal sealed record FileProbeResult(
    VideoFileStatus Status,
    FileIdentity? Identity);

internal static class WindowsFileOperations
{
    private const int ErrorInvalidFunction = 1;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorCallNotImplemented = 120;
    private const int ErrorInvalidLevel = 124;

    internal static FileProbeResult Probe(string path)
    {
        try
        {
            using var handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (GetFileInformationByHandleEx(
                handle,
                FileInfoByHandleClass.FileIdInfo,
                out var information,
                (uint)Marshal.SizeOf<FileIdInfo>()))
            {
                return new(
                    VideoFileStatus.Present,
                    new(
                        information.VolumeSerialNumber,
                        information.FileId.Low,
                        information.FileId.High));
            }

            return Marshal.GetLastPInvokeError() is
                ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter
                or ErrorCallNotImplemented or ErrorInvalidLevel
                ? ProbeBasicIdentity(handle)
                : new(VideoFileStatus.Unavailable, null);
        }
        catch (Exception error) when (
            error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(VideoFileStatus.Missing, null);
        }
        catch (Exception error) when (
            error is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            return new(VideoFileStatus.Unavailable, null);
        }
    }

    internal static FileProbeResult ProbeBasicIdentity(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var information)
            ? new(
                VideoFileStatus.Present,
                new(
                    information.VolumeSerialNumber,
                    ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow,
                    0,
                    FileIdentityKind.Basic64))
            : new(VideoFileStatus.Unavailable, null);

    internal static void MoveToRecycleBin(string path) =>
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
            path,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
            Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        FileInfoByHandleClass fileInformationClass,
        out FileIdInfo fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation fileInformation);

    private enum FileInfoByHandleClass
    {
        FileIdInfo = 18
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId128
    {
        internal ulong Low;
        internal ulong High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        internal ulong VolumeSerialNumber;
        internal FileId128 FileId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal uint FileAttributes;
        internal FILETIME CreationTime;
        internal FILETIME LastAccessTime;
        internal FILETIME LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }
}
