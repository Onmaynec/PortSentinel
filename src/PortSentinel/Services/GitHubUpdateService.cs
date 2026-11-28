using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace PortSentinel.Services;

internal enum UpdateStatus
{
    UpToDate,
    Available,
    Failed
}

internal sealed record ReleaseAsset(string Name, string DownloadUrl);

internal sealed record UpdateCheckResult(
    UpdateStatus Status,
    string Message,
    string? Version = null,
    string? ReleaseUrl = null,
    ReleaseAsset? Package = null,
    ReleaseAsset? Checksum = null);

internal sealed class GitHubUpdateService
{
    private readonly string _owner;
    private readonly string _repository;
    private readonly Version _currentVersion;
    private readonly HttpClient _httpClient;

    public GitHubUpdateService(string owner, string repository, string currentVersion)
    {
        _owner = owner;
        _repository = repository;
        _currentVersion = ParseVersion(currentVersion);
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("PortSentinel", currentVersion));
        _httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            string endpoint = $"https://api.github.com/repos/{_owner}/{_repository}/releases/latest";
            using HttpResponseMessage response = await _httpClient.GetAsync(endpoint, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateStatus.Failed,
                    $"GitHub Releases вернул HTTP {(int)response.StatusCode}.");
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            JsonElement root = document.RootElement;

            string tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
            string versionText = tag.TrimStart('v', 'V');
            Version latest = ParseVersion(versionText);
            string? releaseUrl = root.TryGetProperty("html_url", out JsonElement urlElement)
                ? urlElement.GetString()
                : null;

            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out JsonElement assetsElement))
            {
                foreach (JsonElement asset in assetsElement.EnumerateArray())
                {
                    string? name = asset.GetProperty("name").GetString();
                    string? downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(downloadUrl))
                    {
                        assets.Add(new ReleaseAsset(name, downloadUrl));
                    }
                }
            }

            if (latest <= _currentVersion)
            {
                return new UpdateCheckResult(
                    UpdateStatus.UpToDate,
                    $"Установлена актуальная версия {_currentVersion}.",
                    versionText,
                    releaseUrl);
            }

            string expectedZip = $"PortSentinel-{versionText}-win-x64.zip";
            ReleaseAsset? package = assets.FirstOrDefault(
                asset => asset.Name.Equals(expectedZip, StringComparison.OrdinalIgnoreCase));
            ReleaseAsset? checksum = assets.FirstOrDefault(
                asset => asset.Name.Equals(expectedZip + ".sha256", StringComparison.OrdinalIgnoreCase));

            if (package is null || checksum is null || !IsOfficialAsset(package, versionText) || !IsOfficialAsset(checksum, versionText))
                return new UpdateCheckResult(UpdateStatus.Failed, "Релиз не содержит проверяемую пару ZIP / SHA-256.", versionText, releaseUrl);

            return new UpdateCheckResult(
                UpdateStatus.Available,
                $"Доступна новая версия {versionText}.",
                versionText,
                releaseUrl,
                package,
                checksum);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return new UpdateCheckResult(
                UpdateStatus.Failed,
                $"Не удалось проверить обновления: {ex.Message}");
        }
    }

    public async Task<string> DownloadAndPrepareAsync(
        UpdateCheckResult update,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        if (update.Status != UpdateStatus.Available || update.Package is null || update.Checksum is null ||
            update.Version is null || !IsOfficialAsset(update.Package, update.Version) ||
            !IsOfficialAsset(update.Checksum, update.Version) ||
            update.Package.Name != $"PortSentinel-{update.Version}-win-x64.zip" ||
            update.Checksum.Name != update.Package.Name + ".sha256" ||
            ParseVersion(update.Version) <= _currentVersion)
            throw new InvalidDataException("Необходим официальный ZIP и обязательный SHA-256 новой версии.");

        string root = Path.Combine(Path.GetTempPath(), "PortSentinel", "updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string zipPath = Path.Combine(root, update.Package.Name);
            await DownloadFileAsync(update.Package.DownloadUrl, zipPath, progress, cancellationToken);
            string checksumText = await _httpClient.GetStringAsync(update.Checksum.DownloadUrl, cancellationToken);
            string expected = ParseChecksum(checksumText, update.Package.Name);
            string actual = await ComputeSha256Async(zipPath, cancellationToken);
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 скачанного архива не совпадает с Release.");

            string extracted = Path.Combine(root, "package");
            Directory.CreateDirectory(extracted);
            ExtractSafely(zipPath, extracted);
            ValidateExecutable(Path.Combine(extracted, "portsentinel.exe"), update.Version);
            // Помощник — копия текущего EXE, поэтому он не заблокирован при замене оригинала.
            string current = Environment.ProcessPath ?? throw new InvalidOperationException("Путь процесса недоступен.");
            if (!Path.GetFileName(current).Equals("portsentinel.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Обновление доступно только для portable EXE.");
            File.Copy(current, Path.Combine(root, "portsentinel.exe"));
            using var process = Process.GetCurrentProcess();
            var manifest = new PreparedUpdate(current, process.Id, process.StartTime.ToUniversalTime().Ticks,
                update.Version, expected, update.Package.Name);
            string manifestPath = Path.Combine(root, "update.json");
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest), cancellationToken);
            return manifestPath;
        }
        catch
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public static void LaunchInstaller(string manifestPath)
    {
        string helper = Path.Combine(Path.GetDirectoryName(manifestPath)!, "portsentinel.exe");
        var start = new ProcessStartInfo(helper) { UseShellExecute = false };
        start.ArgumentList.Add("--apply-prepared-update");
        start.ArgumentList.Add(manifestPath);
        if (Process.Start(start) is null) throw new InvalidOperationException("Не удалось запустить помощник обновления.");
    }

    private bool IsOfficialAsset(ReleaseAsset asset, string version) =>
        Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) &&
        uri.AbsolutePath == $"/{_owner}/{_repository}/releases/download/v{version}/{asset.Name}";

    internal static string ParseChecksum(string text, string packageName)
    {
        if (text.Length > 1024) throw new InvalidDataException("Некорректный файл SHA-256.");
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != 2 || tokens[0].Length != 64 || !tokens[0].All(Uri.IsHexDigit) ||
            tokens[1] != packageName)
            throw new InvalidDataException("Некорректный SHA-256 или имя ZIP.");
        return tokens[0];
    }

    internal static void ValidateExecutable(string path, string version)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if ($"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}" != version || info.FilePrivatePart != 0)
            throw new InvalidDataException("Версия EXE не соответствует релизу.");
    }

    public static void OpenReleasePage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    private async Task DownloadFileAsync(
        string url,
        string destination,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _httpClient.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        long total = response.Content.Headers.ContentLength ?? -1;
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using FileStream target = new(destination, FileMode.Create, FileAccess.Write, FileShare.None);

        byte[] buffer = new byte[81920];
        long readTotal = 0;
        while (true)
        {
            int read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            readTotal += read;
            if (readTotal > 150_000_000) throw new InvalidDataException("Превышен лимит загрузки.");
            if (total > 0)
            {
                progress?.Report((int)Math.Clamp(readTotal * 100 / total, 0, 100));
            }
        }

        progress?.Report(100);
    }

    internal static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    internal static readonly string[] PackageFiles = ["README.md", "LICENSE", "CHANGELOG.md", "portsentinel.exe"];

    internal static void ExtractSafely(string zipPath, string destination)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            // Релиз имеет строго плоскую структуру из четырёх файлов.
            if (!PackageFiles.Contains(entry.FullName, StringComparer.Ordinal) ||
                !entries.Add(entry.FullName) || entry.Length <= 0 || entry.Length > 150_000_000 ||
                (total += entry.Length) > 150_000_000)
                throw new InvalidDataException("Недопустимая структура архива обновления.");
        }
        if (entries.Count != PackageFiles.Length)
            throw new InvalidDataException("В архиве отсутствуют обязательные файлы.");
        foreach (ZipArchiveEntry entry in archive.Entries)
            entry.ExtractToFile(Path.Combine(destination, entry.FullName), overwrite: false);
    }

    private static Version ParseVersion(string value)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(value, @"^\d+\.\d+\.\d+$"))
            throw new FormatException("Некорректный номер релиза.");
        return Version.Parse(value);
    }
}
