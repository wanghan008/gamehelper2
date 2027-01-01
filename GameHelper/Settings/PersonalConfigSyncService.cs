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

    /// <summary>Synchronizes an explicit allowlist of personal settings with a private GitHub repository.</summary>
    internal static class PersonalConfigSyncService
    {
        private const string Owner = "wanghan008";
        private const string Repository = "gamehelper2-personal-config";
        private const string ApiRoot = "https://api.github.com";
        private const string CredentialDirectory = "PersonalConfigSync";
        private const string CredentialFileName = "settings.json";
        private static readonly string[] AllowedFiles =
        {
            "configs/core_settings.json",
            "configs/plugins.json",
            "Plugins/AutoHotKeyTrigger/config/settings.txt",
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
                    foreach (var pair in files)
                    {
                        var entry = archive.CreateEntry(pair.Key, CompressionLevel.Optimal);
                        await using var target = entry.Open();
                        await target.WriteAsync(pair.Value, cancellationToken);
                    }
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
                        AllowedFiles.Contains(entry.FullName.Replace('\\\\', '/'), StringComparer.Ordinal));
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

            var root = Path.GetFullPath(Environment.CurrentDirectory) + Path.DirectorySeparatorChar;
            var stagedFiles = new List<(string TemporaryPath, string DestinationPath)>();
            try
            {
                using var stream = File.OpenRead(PendingRestoreFilePath);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                foreach (var entry in archive.Entries)
                {
                    var normalized = entry.FullName.Replace('\\\\', '/');
                    if (!AllowedFiles.Contains(normalized, StringComparer.Ordinal)) continue;

                    var destination = Path.GetFullPath(Path.Combine(
                        Environment.CurrentDirectory, normalized.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("备份包含非法路径，已停止恢复。");

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    var temporary = destination + ".restore.tmp";
                    using var source = entry.Open();
                    using var target = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None);
                    source.CopyTo(target);
                    stagedFiles.Add((temporary, destination));
                }

                if (stagedFiles.Count == 0)
                    throw new InvalidDataException("备份中没有可识别的 GameHelper2 配置文件。");

                // All files are fully staged before replacing any live configuration.
                foreach (var file in stagedFiles)
                    File.Move(file.TemporaryPath, file.DestinationPath, overwrite: true);

                File.Delete(PendingRestoreFilePath);
                Console.WriteLine($"[PersonalConfigSync] Applied {stagedFiles.Count} restored config files before startup.");
            }
            catch (Exception ex)
            {
                foreach (var file in stagedFiles)
                {
                    try { if (File.Exists(file.TemporaryPath)) File.Delete(file.TemporaryPath); }
                    catch { /* Keep the original restore error. */ }
                }

                // Keep pending-restore.zip so the user can retry on the next launch.
                Console.WriteLine($"[PersonalConfigSync] Startup restore failed; staged backup was kept for retry: {ex}");
                throw new InvalidOperationException(
                    "应用云端配置恢复失败。待恢复备份仍保留在本机，请检查 Error.log 后重试。", ex);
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
            foreach (var relative in AllowedFiles)
            {
                var path = Path.Combine(Environment.CurrentDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path)) result[relative] = File.ReadAllBytes(path);
            }
            return result;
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
