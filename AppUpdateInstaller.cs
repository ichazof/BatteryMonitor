using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace BatteryMonitor;

internal static class AppUpdateInstaller
{
    private const string HelperName = "BatteryMonitor.Update.exe";
    private const string JobName = "update.json";
    private const string InstallLog = "msi.log";
    private const string OwnerFile = "active.lock";
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BatteryMonitor", "Updates");

    private sealed record UpdateJob(string Executable, Version Version, bool Installed, long Size, string Digest,
        int ParentPid, long ParentStarted);

    public static async Task StartAsync(AppRelease release, CancellationToken cancellation)
    {
        string directory = Path.Combine(Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        bool delegated = false;
        try
        {
            await GitHubUpdates.DownloadAsync(release,
                Path.Combine(directory, GitHubUpdates.PackageName(release.Installed)), cancellation).ConfigureAwait(false);
            using var parent = Process.GetCurrentProcess();
            var job = new UpdateJob(Application.ExecutablePath, release.Version, release.Installed, release.Size,
                release.Digest, parent.Id, parent.StartTime.ToUniversalTime().Ticks);
            File.WriteAllText(Path.Combine(directory, JobName), JsonSerializer.Serialize(job));

            string helper = Path.Combine(directory, HelperName);
            using (var original = File.Open(job.Executable, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var copy = File.Create(helper))
                await original.CopyToAsync(copy, cancellation).ConfigureAwait(false);

            cancellation.ThrowIfCancellationRequested();
            using var process = Launch(helper, "--apply-update");
            delegated = true;
        }
        finally
        {
            if (!delegated) TryClean(directory);
        }
    }

    public static int Apply()
    {
        string directory = Path.GetDirectoryName(Application.ExecutablePath)!;
        if (!IsStagingDirectory(directory) || Path.GetFileName(Application.ExecutablePath) != HelperName) return 2;

        UpdateJob? job = null;
        bool canRestart = false;
        string? backup = null;
        try
        {
            using var active = File.Open(Path.Combine(directory, OwnerFile), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            job = JsonSerializer.Deserialize<UpdateJob>(File.ReadAllText(Path.Combine(directory, JobName)));
            if (job?.Version is null || job.Version <= GitHubUpdates.CurrentVersion ||
                job.Digest is null || !GitHubUpdates.ValidDigest(job.Digest) ||
                job.Size is <= 0 or > GitHubUpdates.PackageLimit ||
                string.IsNullOrWhiteSpace(job.Executable) || !Path.IsPathFullyQualified(job.Executable))
                throw new InvalidDataException("Параметры обновления недействительны.");

            WaitForParent(job);
            using var instance = new Mutex(false, InstanceHandoff.MutexName);
            if (!InstanceHandoff.TryTakeMutex(instance, TimeSpan.FromSeconds(4)))
                throw new IOException("BatteryMonitor уже запущен. Закройте его и повторите обновление.");

            try
            {
                if (ReadVersion(job.Executable) != GitHubUpdates.CurrentVersion ||
                    job.Installed != AppSettings.IsInstalledCopy(job.Executable))
                    throw new InvalidDataException("Версия или расположение BatteryMonitor изменились.");

                canRestart = true;
                string package = Path.Combine(directory, GitHubUpdates.PackageName(job.Installed));
                using var input = File.OpenRead(package);
                if (input.Length != job.Size || !GitHubUpdates.MatchesDigest(SHA256.HashData(input), job.Digest))
                    throw GitHubUpdates.InvalidPackage();
                input.Position = 0;
                if (job.Installed)
                    InstallMsi(job, package, directory);
                else
                    backup = InstallPortable(job, input);
            }
            finally { instance.ReleaseMutex(); }

            using var restarted = Launch(job.Executable, "--background");
            if (backup is not null)
            {
                if (restarted.WaitForExit(1500) && restarted.ExitCode != 0)
                    throw new IOException("Новая портативная версия завершилась при запуске.");
                TryDelete(backup);
            }
            return 0;
        }
        catch (Exception ex) when (IsUpdateError(ex))
        {
            var message = ex.Message;
            if (backup is not null && job is not null)
            {
                try { File.Replace(backup, job.Executable, null); }
                catch (Exception rollbackError) when (IsUpdateError(rollbackError))
                {
                    message += $"\nРезервная копия: {backup}";
                }
            }
            if (canRestart && job is not null && File.Exists(job.Executable))
            {
                try { using var restored = Launch(job.Executable, "--background"); }
                catch (Exception launchError) when (IsUpdateError(launchError)) { }
            }
            MessageBox.Show(message, "BatteryMonitor — обновление", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    private static void WaitForParent(UpdateJob job)
    {
        Process parent;
        try { parent = Process.GetProcessById(job.ParentPid); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            try
            {
                if (parent.StartTime.ToUniversalTime().Ticks == job.ParentStarted && !parent.WaitForExit(30000))
                    throw new IOException("BatteryMonitor не успел завершить работу. Повторите обновление.");
            }
            catch (InvalidOperationException) when (parent.HasExited) { }
        }
    }

    private static void InstallMsi(UpdateJob job, string package, string directory)
    {
        string log = Path.Combine(directory, InstallLog);
        using var installer = Launch(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
            "/i", package, "/quiet", "/norestart", "/l*v", log);
        installer.WaitForExit();
        if (installer.ExitCode == 3010 && ReadVersion(job.Executable) != job.Version)
            throw new IOException("Windows завершит обновление после перезагрузки.");
        if (installer.ExitCode is not (0 or 3010) || ReadVersion(job.Executable) != job.Version)
            throw new IOException($"Windows Installer не завершил обновление (код {installer.ExitCode}).\nЖурнал: {log}");
    }

    private static string InstallPortable(UpdateJob job, Stream package)
    {
        using var zip = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        var executables = zip.Entries.Where(entry => entry.FullName == "BatteryMonitor.exe").Take(2).ToArray();
        if (executables.Length != 1 || executables[0].Length is <= 0 or > GitHubUpdates.PackageLimit)
            throw new InvalidDataException("В портативном архиве нет подходящего BatteryMonitor.exe.");

        string suffix = Guid.NewGuid().ToString("N");
        string candidate = job.Executable + "." + suffix + ".new";
        string backup = job.Executable + "." + suffix + ".bak";
        try
        {
            using (var output = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write))
            using (var source = executables[0].Open())
            {
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = source.Read(buffer)) != 0)
                {
                    total += count;
                    if (total > executables[0].Length) throw new InvalidDataException("Портативный архив повреждён.");
                    output.Write(buffer, 0, count);
                }
                if (total != executables[0].Length) throw new InvalidDataException("Портативный архив повреждён.");
            }

            if (ReadVersion(candidate) != job.Version)
                throw new InvalidDataException("Версия файла в портативном архиве отличается от версии релиза.");
            try { File.Replace(candidate, job.Executable, backup); }
            catch (IOException) when (!File.Exists(job.Executable) && File.Exists(backup))
            {
                File.Move(backup, job.Executable);
                throw;
            }
            return backup;
        }
        finally { TryDelete(candidate); }
    }

    private static Version? ReadVersion(string path)
    {
        if (!File.Exists(path)) return null;
        var info = FileVersionInfo.GetVersionInfo(path);
        return new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    private static Process Launch(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("Не удалось запустить процесс обновления.");
    }

    internal static bool IsUpdateError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or
            ArgumentException or JsonException or System.Net.Http.HttpRequestException or KeyNotFoundException or
            System.Security.SecurityException;

    internal static void CleanOldFiles()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (string directory in Directory.EnumerateDirectories(Root))
                if (IsStagingDirectory(directory) && Directory.GetLastWriteTimeUtc(directory) < DateTime.UtcNow.AddDays(-2))
                    TryClean(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsStagingDirectory(string path) =>
        string.Equals(Path.GetDirectoryName(path), Root, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(Path.GetFileName(path), "N", out _) &&
        !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static void TryClean(string directory)
    {
        foreach (string name in new[] { HelperName, JobName, InstallLog, OwnerFile,
                     GitHubUpdates.PackageName(true), GitHubUpdates.PackageName(false) })
            TryDelete(Path.Combine(directory, name));
        try { Directory.Delete(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
