using Dabom.Library;
using Microsoft.Win32.SafeHandles;
using System.IO;

namespace Dabom.Tests;

[TestClass]
public sealed class WindowsFileOperationsTests
{
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Probe_SameFileTwice_ReturnsSameIdentity(bool useBasicIdentity)
    {
        var root = Directory.CreateTempSubdirectory("dabom-file-id-");
        try
        {
            var path = Path.Combine(root.FullName, "Movie.mkv");
            File.WriteAllText(path, "original");

            var first = Probe(path, useBasicIdentity);
            var second = Probe(path, useBasicIdentity);

            Assert.AreEqual(VideoFileStatus.Present, first.Status);
            Assert.IsNotNull(first.Identity);
            Assert.AreEqual(first, second);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void Probe_ReplacementMovedOverPath_ReturnsReplacementIdentity(
        bool useBasicIdentity)
    {
        var root = Directory.CreateTempSubdirectory("dabom-file-replace-");
        try
        {
            var path = Path.Combine(root.FullName, "Movie.mkv");
            var replacement = Path.Combine(root.FullName, "Replacement.mkv");
            File.WriteAllText(path, "original");
            File.WriteAllText(replacement, "replacement");
            var original = Probe(path, useBasicIdentity);
            var replacementBeforeMove = Probe(replacement, useBasicIdentity);

            File.Move(replacement, path, true);
            var current = Probe(path, useBasicIdentity);

            Assert.AreEqual(VideoFileStatus.Present, current.Status);
            Assert.AreNotEqual(original.Identity, current.Identity);
            Assert.AreEqual(replacementBeforeMove.Identity, current.Identity);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [TestMethod]
    public void Probe_MissingPath_ReturnsMissingWithoutIdentity()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"dabom-missing-{Guid.NewGuid():N}",
            "Movie.mkv");

        var result = WindowsFileOperations.Probe(path);

        Assert.AreEqual(VideoFileStatus.Missing, result.Status);
        Assert.IsNull(result.Identity);
    }

    [TestMethod]
    public void ProbeBasicIdentity_InvalidHandle_ReturnsUnavailableWithoutIdentity()
    {
        using var handle = new SafeFileHandle(nint.Zero, ownsHandle: false);

        var result = WindowsFileOperations.ProbeBasicIdentity(handle);

        Assert.AreEqual(VideoFileStatus.Unavailable, result.Status);
        Assert.IsNull(result.Identity);
    }

    [TestMethod]
    public void FileIdentity_DifferentFormatsWithSameNumbers_AreNotEqual()
    {
        var extended = new FileIdentity(7, 10, 0);
        var basic = new FileIdentity(7, 10, 0, FileIdentityKind.Basic64);

        Assert.AreNotEqual(extended, basic);
    }

    private static FileProbeResult Probe(string path, bool useBasicIdentity)
    {
        if (!useBasicIdentity) return WindowsFileOperations.Probe(path);

        using var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return WindowsFileOperations.ProbeBasicIdentity(handle);
    }
}
