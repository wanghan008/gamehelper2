// <copyright file="PersonalConfigSyncService.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper.Settings
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.IO.Compression;
    using System.Linq;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;

    /// <summary>Synchronizes core settings and every plugin's persisted config directory with a private GitHub repository.</summary>
    internal static class PersonalConfigSyncService
    {
        private const string Owner = "wanghan008";
        private const string Repository = "gamehelper2-personal-config";
        private const string ApiRoot = "https://api.github.com";
        private const string CredentialDirectory = "PersonalConfigSync";
        private const string CredentialFileName = "settings.json";
        private const string ManifestFileName = "manifest.json";
        private static readonly string[] CoreConfigFiles =
        {
            "configs/core_settings.json",
            "configs/plugins.json",
        };
        private static readonly HttpClient Client = CreateClient();
        private static readonly SemaphoreSlim OperationLock = new(1, 1);

        private sealed class LocalSettings
        {
            public string EncryptedToken { get; set; } = string.Empty;
        }

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GameHelper2-PersonalConfigSync/1.0");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            return client;
        }

        private static string PendingRestoreFilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GameHelper2", CredentialDirectory, "pending-restore.zip");

        private static string SettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GameHelper2", CredentialDirectory, CredentialFileName);

        private static string? ReadToken()
        {
            try
            {
                if (!File.Exists(SettingsPath)) return null;
                var settings = JsonConvert.DeserializeObject<LocalSettings>(File.ReadAllText(SettingsPath));
                if (string.IsNullOrWhiteSpace(settings?.EncryptedToken)) return null;
                var encrypted = Convert.FromBase64String(settings.EncryptedToken);
                var plain = ProtectedData.Unprotect(encrypted, optionalEntropy: null, DataProtectionScope.CurrentUser);
                try { return Encoding.UTF8.GetString(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PersonalConfigSync] Cannot read protected credentials: {ex.Message}");
                return null;
            }
        }

        internal static bool HasCredentials => !string.IsNullOrWhiteSpace(ReadToken());

        internal static void SaveCredentials(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("GitHub token is empty.", nameof(token));
            var plain = Encoding.UTF8.GetBytes(token.Trim());
            try
            {
                var encrypted = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                var settings = new LocalSettings { EncryptedToken = Convert.ToBase64String(encrypted) };
                File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(settings, Formatting.Indented));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        private static HttpRequestMessage CreateRequest(HttpMethod method, string path, string token)
        {
            var url = string.IsNullOrEmpty(path)
                ? $"{ApiRoot}/repos/{Owner}/{Repository}"
                : $"{ApiRoot}/repos/{Owner}/{Repository}/{path}";
            var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return request;
        }

        internal static async Task TestConnectionAsync(CancellationToken cancellationToken = default)
        {
            var token = ReadToken() ?? throw new InvalidOperationException("请先保存 GitHub Token。");
            using var request = CreateRequest(HttpMethod.Get, "", token);
            using var response = await Client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new InvalidOperationException($"GitHub 连接失败 ({(int)response.StatusCode}): {GetApiMessage(detail)}");
            }

            var json = JObject.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (!string.Equals((string?)json["private"], "true", StringComparison.OrdinalIgnoreCase) &&
                json["private"]?.Value<bool>() != true)
            {
                throw new InvalidOperationException("目标仓库不是 Private，已停止同步。");
            }
        }

        internal static async Task BackupAsync(CancellationToken cancellationToken = default)
        {
            await OperationLock.WaitAsync(cancellationToken);
            try
            {
                var token = ReadToken() ?? throw new InvalidOperationException("尚未配置 GitHub Token。");
                var files = ReadAllowedFiles();
                if (!files.ContainsKey("configs/core_settings.json"))
                    throw new FileNotFoundException("找不到 configs/core_settings.json，无法创建配置备份。");

                using var memory = new MemoryStream();
                using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var pair in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        var entry = archive.CreateEntry(pair.Key, CompressionLevel.Optimal);
                        await using var target = entry.Open();
                        await target.WriteAsync(pair.Value, cancellationToken);
                    }

                    var pluginFiles = files.Keys
                        .Where(path => path.StartsWith("Plugins/", StringComparison.Ordinal))
                        .ToArray();
                    var manifest = new
                    {
                        formatVersion = 1,
                        createdUtc = DateTime.UtcNow,
                        totalFiles = files.Count,
                        pluginCount = pluginFiles.Select(path => path.Split('/')[1])
                            .Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                        plugins = pluginFiles.GroupBy(path => path.Split('/')[1], StringComparer.OrdinalIgnoreCase)
                            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(group => new
                            {
                                name = group.Key,
                                fileCount = group.Count(),
                                files = group.OrderBy(path => path, StringComparer.Ordinal)
                                    .Select(path => new
                                    {
                                        path,
                                        size = files[path].LongLength,
                                        sha256 = Convert.ToHexString(SHA256.HashData(files[path])),
                                    }),
                            }),
                    };
                    var manifestEntry = archive.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
                    await using var manifestTarget = manifestEntry.Open();
                    var manifestBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(manifest, Formatting.Indented));
                    await manifestTarget.WriteAsync(manifestBytes, cancellationToken);
                    Console.WriteLine($"[PersonalConfigSync] Backup includes {files.Count} files across {pluginFiles.Select(path => path.Split('/')[1]).Distinct(StringComparer.OrdinalIgnoreCase).Count()} plugins.");
                }

                var fileName = $"GameHelper2-config-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}.zip";
                var path = $"contents/snapshots/{fileName}";
                var payload = new JObject
                {
                    ["message"] = $"Backup GameHelper2 config {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC",
                    ["content"] = Convert.ToBase64String(memory.ToArray()),
                    ["branch"] = "main",
                };
                using var request = CreateRequest(HttpMethod.Put, path, token);
                request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                using var response = await Client.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var detail = await response.Content.ReadAsStringAsync(cancellationToken);
                    throw new InvalidOperationException($"上传备份失败 ({(int)response.StatusCode}): {GetApiMessage(detail)}");
                }
            }
            finally
            {
                OperationLock.Release();
            }
        }

        internal static async Task RestoreLatestAsync(CancellationToken cancellationToken = default)
        {
            await OperationLock.WaitAsync(cancellationToken);
            try
            {
                var token = ReadToken() ?? throw new InvalidOperationException("尚未配置 GitHub Token。");
                using var listRequest = CreateRequest(HttpMethod.Get, "contents/snapshots?ref=main", token);
                using var listResponse = await Client.SendAsync(listRequest, cancellationToken);
                if (!listResponse.IsSuccessStatusCode)
                {
                    var detail = await listResponse.Content.ReadAsStringAsync(cancellationToken);
                    throw new InvalidOperationException($"读取备份列表失败 ({(int)listResponse.StatusCode}): {GetApiMessage(detail)}");
                }

                var items = JArray.Parse(await listResponse.Content.ReadAsStringAsync(cancellationToken));
                var latest = items.OfType<JObject>()
                    .Where(item => ((string?)item["name"])?.StartsWith("GameHelper2-config-", StringComparison.Ordinal) == true
                        && ((string?)item["name"])?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true)
                    .OrderByDescending(item => (string?)item["name"], StringComparer.Ordinal)
                    .FirstOrDefault();
                if (latest == null) throw new FileNotFoundException("私有仓库中还没有配置备份。");

                var downloadUrl = (string?)latest["download_url"]
                    ?? throw new InvalidDataException("备份文件缺少下载地址。");
                using var download = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
                download.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var downloadResponse = await Client.SendAsync(download, cancellationToken);
                downloadResponse.EnsureSuccessStatusCode();
                var zipBytes = await downloadResponse.Content.ReadAsByteArrayAsync(cancellationToken);

                var localBackup = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "GameHelper2", CredentialDirectory, $"before-restore-{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}.zip");
                Directory.CreateDirectory(Path.GetDirectoryName(localBackup)!);
                await File.WriteAllBytesAsync(localBackup, CreateLocalBackup(), cancellationToken);

                // Validate the downloaded archive now, but do not overwrite live config files.
                // The running process still holds the old settings in memory and would save them
                // over the restored files during its next autosave or shutdown.
                using (var validationStream = new MemoryStream(zipBytes))
                using (var validationArchive = new ZipArchive(validationStream, ZipArchiveMode.Read))
                {
                    var hasRestorableFiles = validationArchive.Entries.Any(entry =>
                        IsAllowedBackupPath(entry.FullName.Replace('\\', '/')));
                    if (!hasRestorableFiles)
                        throw new InvalidDataException("备份中没有可识别的 GameHelper2 配置文件。");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(PendingRestoreFilePath)!);
                var pendingTempPath = PendingRestoreFilePath + ".tmp";
                await File.WriteAllBytesAsync(pendingTempPath, zipBytes, cancellationToken);
                File.Move(pendingTempPath, PendingRestoreFilePath, overwrite: true);
            }
            finally
            {
                OperationLock.Release();
            }
        }

        /// <summary>Applies a staged restore before Core settings and plugins are loaded at startup.</summary>
        internal static void ApplyPendingRestoreBeforeStartup()
        {
            if (!File.Exists(PendingRestoreFilePath)) return;

            var staged = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var originals = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
            var temporaryPaths = new List<string>();
            var appliedPaths = new List<string>();
            try
            {
                using (var stream = File.OpenRead(PendingRestoreFilePath))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    foreach (var entry in archive.Entries)
                    {
                        var normalized = entry.FullName.Replace('\\', '/');
                        if (string.Equals(normalized, ManifestFileName, StringComparison.Ordinal))
                            continue;
                        if (!IsAllowedBackupPath(normalized))
                            throw new InvalidDataException($"备份包含不允许恢复的文件路径：{entry.FullName}");
                        if (staged.ContainsKey(normalized))
                            throw new InvalidDataException($"备份包含重复配置文件：{normalized}");

                        using var source = entry.Open();
                        using var buffer = new MemoryStream();
                        source.CopyTo(buffer);
                        staged.Add(normalized, buffer.ToArray());
                    }
                }

                if (!staged.ContainsKey("configs/core_settings.json"))
                    throw new InvalidDataException("备份缺少核心配置文件 configs/core_settings.json。");

                // Reject malformed JSON before touching any live file.
                foreach (var path in new[] { "configs/core_settings.json", "configs/plugins.json" })
                {
                    if (staged.TryGetValue(path, out var bytes))
                    {
                        using var json = new MemoryStream(bytes);
                        using var reader = new StreamReader(json);
                        JToken.Parse(reader.ReadToEnd());
                    }
                }

                var root = Path.GetFullPath(Environment.CurrentDirectory) + Path.DirectorySeparatorChar;
                foreach (var pair in staged)
                {
                    var destination = Path.GetFullPath(Path.Combine(
                        Environment.CurrentDirectory, pair.Key.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                        !HasSafeExistingDirectoryChain(root, destination))
                        throw new InvalidDataException("备份包含非法路径或目标目录链接，已停止恢复。");

                    originals[pair.Key] = File.Exists(destination) ? File.ReadAllBytes(destination) : null;
                    var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".restore.tmp";
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.WriteAllBytes(temporary, pair.Value);
                    temporaryPaths.Add(temporary);
                }

                var index = 0;
                foreach (var pair in staged)
                {
                    var destination = Path.GetFullPath(Path.Combine(
                        Environment.CurrentDirectory, pair.Key.Replace('/', Path.DirectorySeparatorChar)));
                    File.Move(temporaryPaths[index++], destination, overwrite: true);
                    appliedPaths.Add(pair.Key);
                }

                File.Delete(PendingRestoreFilePath);
                Console.WriteLine($"[PersonalConfigSync] Applied {appliedPaths.Count} restored config files before startup.");
            }
            catch (Exception ex)
            {
                foreach (var temporary in temporaryPaths)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch { /* Preserve the original restore error. */ }
                }

                // Roll back every target to its exact pre-restore bytes (or absence).
                foreach (var path in appliedPaths.AsEnumerable().Reverse())
                {
                    try
                    {
                        var destination = Path.GetFullPath(Path.Combine(
                            Environment.CurrentDirectory, path.Replace('/', Path.DirectorySeparatorChar)));
                        var original = originals[path];
                        if (original == null)
                        {
                            if (File.Exists(destination)) File.Delete(destination);
                        }
                        else
                        {
                            var rollback = destination + "." + Guid.NewGuid().ToString("N") + ".rollback.tmp";
                            File.WriteAllBytes(rollback, original);
                            File.Move(rollback, destination, overwrite: true);
                        }
                    }
                    catch (Exception rollbackError)
                    {
                        Console.WriteLine($"[PersonalConfigSync] CRITICAL: rollback failed for {path}: {rollbackError}");
                    }
                }

                // Quarantine the failed package so it cannot block every subsequent launch.
                try
                {
                    var failedPath = PendingRestoreFilePath + $".failed-{DateTime.UtcNow:yyyyMMddHHmmss}";
                    if (File.Exists(PendingRestoreFilePath))
                        File.Move(PendingRestoreFilePath, failedPath, overwrite: false);
                }
                catch (Exception quarantineError)
                {
                    Console.WriteLine($"[PersonalConfigSync] Could not quarantine failed restore package: {quarantineError}");
                }

                Console.WriteLine($"[PersonalConfigSync] Restore failed; original settings were rolled back where possible: {ex}");
                throw new InvalidOperationException("个人配置恢复失败。已尝试回滚原配置，程序将继续启动；失败备份已隔离，请检查 Error.log。", ex);
            }
        }

        internal static async Task BackupOnExitAsync()
        {
            if (!HasCredentials) return;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await BackupAsync(timeout.Token);
                Console.WriteLine("[PersonalConfigSync] Exit backup uploaded.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PersonalConfigSync] Exit backup failed: {ex.Message}");
            }
        }

        private static Dictionary<string, byte[]> ReadAllowedFiles()
        {
            var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var relative in CoreConfigFiles)
            {
                var path = Path.Combine(Environment.CurrentDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) result[relative] = File.ReadAllBytes(path);
            }

            var pluginsRoot = Path.Combine(Environment.CurrentDirectory, "Plugins");
            if (Directory.Exists(pluginsRoot))
            {
                foreach (var pluginDirectory in Directory.EnumerateDirectories(pluginsRoot))
                {
                    var pluginName = Path.GetFileName(pluginDirectory);
                    if (!IsSafePathSegment(pluginName) ||
                        (File.GetAttributes(pluginDirectory) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    var configDirectory = Path.Combine(pluginDirectory, "config");
                    if (!Directory.Exists(configDirectory) ||
                        (File.GetAttributes(configDirectory) & FileAttributes.ReparsePoint) != 0)
                        continue;

                    foreach (var file in EnumerateConfigFiles(configDirectory))
                    {
                        var relative = Path.GetRelativePath(Environment.CurrentDirectory, file)
                            .Replace(Path.DirectorySeparatorChar, '/');
                        if (IsAllowedBackupPath(relative))
                            result[relative] = File.ReadAllBytes(file);
                    }
                }
            }

            return result;
        }

        private static IEnumerable<string> EnumerateConfigFiles(string directory)
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    yield return file;
            }

            foreach (var subdirectory in Directory.EnumerateDirectories(directory))
            {
                if ((File.GetAttributes(subdirectory) & FileAttributes.ReparsePoint) != 0)
                    continue;

                foreach (var file in EnumerateConfigFiles(subdirectory))
                    yield return file;
            }
        }

        private static bool IsAllowedBackupPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\\') ||
                path.StartsWith("/", StringComparison.Ordinal) ||
                path.Split('/').Any(segment => !IsSafePathSegment(segment)))
                return false;

            if (CoreConfigFiles.Contains(path, StringComparer.Ordinal))
                return true;

            var segments = path.Split('/');
            return segments.Length >= 4 &&
                string.Equals(segments[0], "Plugins", StringComparison.Ordinal) &&
                string.Equals(segments[2], "config", StringComparison.Ordinal) &&
                segments.Skip(1).All(IsSafePathSegment);
        }

        private static bool IsSafePathSegment(string segment)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment == "." || segment == "..")
                return false;

            return segment.All(character =>
                char.IsLetterOrDigit(character) || character == '-' ||
                character == '_' || character == '.' || character == ' ');
        }

        private static bool HasSafeExistingDirectoryChain(string rootWithSeparator, string destination)
        {
            var relative = Path.GetRelativePath(rootWithSeparator, destination);
            var current = rootWithSeparator.TrimEnd(Path.DirectorySeparatorChar);
            var segments = relative.Split(Path.DirectorySeparatorChar);
            foreach (var segment in segments.Take(segments.Length - 1))
            {
                current = Path.Combine(current, segment);
                if (Directory.Exists(current) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }

            return true;
        }

        private static byte[] CreateLocalBackup()
        {
            using var memory = new MemoryStream();
            using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var pair in ReadAllowedFiles())
                {
                    var entry = archive.CreateEntry(pair.Key, CompressionLevel.Optimal);
                    using var target = entry.Open();
                    target.Write(pair.Value, 0, pair.Value.Length);
                }
            }
            return memory.ToArray();
        }

        private static string GetApiMessage(string response)
        {
            try { return (string?)JObject.Parse(response)["message"] ?? response; }
            catch { return response; }
        }
    }
}
