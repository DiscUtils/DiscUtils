#if NETCOREAPP
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs;

public class Ntfs3gMirrorTest
{
    private sealed class Ntfs3gFactAttribute : FactAttribute
    {
        public Ntfs3gFactAttribute()
        {
            var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
            if (!OperatingSystem.IsLinux() || !new[] { "ntfs-3g.probe", "ntfsls", "ntfscat" }
                .All(tool => paths.Any(dir => System.IO.File.Exists(Path.Combine(dir, tool)))))
                Skip = "Requires Linux and the ntfs-3g utilities.";
        }
    }

    private static byte[] Run(string program, params string[] args)
    {
        var info = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var bytes = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(bytes);
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"{program} exited {process.ExitCode}: {errors.GetAwaiter().GetResult()}");
        return bytes.ToArray();
    }

    [Ntfs3gFact]
    public void DirectoryWorkloadRemainsMountableForWrite()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var volume = System.IO.File.OpenWrite(path))
            using (var source = Journal.NtfsJournalWindowsSampleTest.LoadVolume("s64k"))
            {
                Assert.True(NtfsJournal.Replay(source).Replayed);
                source.Position = 0;
                source.CopyTo(volume);
            }
            Run("ntfs-3g.probe", "--readwrite", path);
            using (var volume = System.IO.File.Open(path, FileMode.Open, FileAccess.ReadWrite))
            using (var fs = new NtfsFileSystem(volume))
            {
                fs.CreateDirectory("crosscheck");
                for (int i = 0; i < 180; i++) fs.WriteAllBytes($"crosscheck/f{i:D3}", new byte[] { 10, 20, 30 });
                for (int i = 0; i < 140; i++) fs.DeleteFile($"crosscheck/f{i:D3}");
                for (int i = 180; i < 260; i++) fs.OpenFile($"crosscheck/f{i:D3}", FileMode.CreateNew).Dispose();
                fs.SetLastWriteTimeUtc("", new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
            }
            Run("ntfs-3g.probe", "--readwrite", path);
            var names = Encoding.UTF8.GetString(Run("ntfsls", "-p", "/crosscheck", path))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(name => name != ".").Order(StringComparer.Ordinal);
            Assert.Equal(Enumerable.Range(140, 120).Select(i => $"f{i:D3}"), names);
            Assert.Equal(new byte[] { 10, 20, 30 }, Run("ntfscat", path, "/crosscheck/f140"));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}
#endif
