using System.Diagnostics;
using System.Text.Json;

namespace PortSentinel.Services;

internal sealed record PreparedUpdate(string CurrentExe, int ParentPid, long ParentStartTicks,
    string Version, string Sha256, string ZipName)
{
    public static async Task<int> ApplyAsync(string manifestPath)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        string staging = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "PortSentinel", "updates"));
        if (!string.Equals(Path.GetDirectoryName(root), staging, StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact(Path.GetFileName(root), "N", out _) ||
            Path.GetFileName(manifestPath) != "update.json" ||
            !string.Equals(Environment.ProcessPath, Path.Combine(root, "portsentinel.exe"), StringComparison.OrdinalIgnoreCase))
            return 1;

        try
        {
            var manifest = JsonSerializer.Deserialize<PreparedUpdate>(await File.ReadAllTextAsync(manifestPath))
                ?? throw new InvalidDataException("Повреждён манифест обновления.");
            if (Path.GetFileName(manifest.CurrentExe) != "portsentinel.exe" ||
                manifest.ZipName != $"PortSentinel-{manifest.Version}-win-x64.zip" ||
                !System.Text.RegularExpressions.Regex.IsMatch(manifest.Version, @"^\d+\.\d+\.\d+$") ||
                System.Version.Parse(manifest.Version) <= System.Version.Parse(Program.Version))
                throw new InvalidDataException("Некорректный манифест обновления.");
            string app = Path.GetDirectoryName(Path.GetFullPath(manifest.CurrentExe))!;
            // Родитель должен быть именно тем экземпляром, который подготовил обновление.
            try
            {
                using var parent = Process.GetProcessById(manifest.ParentPid);
                if (parent.StartTime.ToUniversalTime().Ticks == manifest.ParentStartTicks)
                {
                    if (!string.Equals(parent.MainModule?.FileName, manifest.CurrentExe, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Родительский процесс не соответствует манифесту.");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    await parent.WaitForExitAsync(timeout.Token);
                }
            }
            catch (ArgumentException) { /* Родитель уже завершён. */ }

            string zip = Path.Combine(root, manifest.ZipName);
            string actual = await GitHubUpdateService.ComputeSha256Async(zip, CancellationToken.None);
            if (!actual.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Архив изменён после подготовки.");
            string package = Path.Combine(root, "verified");
            Directory.CreateDirectory(package);
            GitHubUpdateService.ExtractSafely(zip, package);
            GitHubUpdateService.ValidateExecutable(Path.Combine(package, "portsentinel.exe"), manifest.Version);
            string backup = Path.Combine(root, "backup");
            // Блокировка не затрагивает БД и исключает конкурирующие помощники.
            using var updateLock = new FileStream(Path.Combine(app, ".portsentinel-update.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var current = FileVersionInfo.GetVersionInfo(manifest.CurrentExe);
            if (new System.Version(current.FileMajorPart, current.FileMinorPart, current.FileBuildPart) >= System.Version.Parse(manifest.Version))
                throw new InvalidOperationException("Версия уже установлена или новее подготовленного обновления.");
            ApplyFiles(package, app, backup, () => VerifyVersion(manifest.CurrentExe, manifest.Version));
            File.WriteAllText(Path.Combine(root, "result.txt"), "OK");
            Process.Start(new ProcessStartInfo(manifest.CurrentExe) { UseShellExecute = false, WorkingDirectory = app });
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Обновление не завершено: {ex.Message}. Резервная копия: {Path.Combine(root, "backup")}");
            try { File.WriteAllText(Path.Combine(root, "result.txt"), ex.ToString()); } catch (IOException) { }
            return 1;
        }
    }

    internal static void ApplyFiles(string package, string app, string backup, Action verify)
    {
        Directory.CreateDirectory(backup);
        foreach (string name in GitHubUpdateService.PackageFiles)
        {
            string original = Path.Combine(app, name);
            if (File.Exists(original)) File.Copy(original, Path.Combine(backup, name), overwrite: false);
        }

        var changed = new List<string>();
        try
        {
            foreach (string name in GitHubUpdateService.PackageFiles)
            {
                changed.Add(name);
                ReplaceFile(Path.Combine(package, name), Path.Combine(app, name));
            }
            verify();
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (string name in changed.AsEnumerable().Reverse())
            {
                try
                {
                    string original = Path.Combine(backup, name);
                    string destination = Path.Combine(app, name);
                    if (File.Exists(original)) ReplaceFile(original, destination);
                    else File.Delete(destination);
                }
                catch (Exception rollbackError) { errors.Add(rollbackError); }
            }
            if (errors.Count > 1) throw new AggregateException("Откат неполный; используется сохранённая копия.", errors);
            throw;
        }
    }

    private static void ReplaceFile(string source, string destination)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary);
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static void VerifyVersion(string executable, string version)
    {
        GitHubUpdateService.ValidateExecutable(executable, version);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true
        };
        start.ArgumentList.Add("--version");
        using var process = Process.Start(start) ?? throw new IOException("Не удалось проверить новый EXE.");
        if (!process.WaitForExit(10_000))
        {
            process.Kill();
            process.WaitForExit();
            throw new IOException("Новая версия не ответила на --version.");
        }
        if (process.ExitCode != 0 || process.StandardOutput.ReadToEnd().Trim() != $"PortSentinel {version}")
            throw new IOException("Проверка новой версии завершилась ошибкой.");
    }
}
