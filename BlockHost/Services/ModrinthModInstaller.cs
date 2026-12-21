
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace BlockHost.Services
{
    public sealed class ModrinthModInstaller
    {
        private static readonly HttpClient httpClient = new()
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        public async Task<ModrinthInstallResult> InstallAsync(
            string projectId,
            string projectTitle,
            string minecraftVersion,
            string loader,
            string modsDirectory,
            Func<string, Task>? reportProgress = null,
            Func<string, Task<bool>>? confirmOverwrite = null,
            string? selectedVersionId = null)
        {
            List<InstallPackage> packages = new();

            Dictionary<string, string> resolvedProjects =
                new(StringComparer.OrdinalIgnoreCase);

            HashSet<string> visiting =
                new(StringComparer.OrdinalIgnoreCase);

            await ReportAsync(reportProgress, "Resolving required dependencies...");

            JsonElement rootVersion;
            if (!string.IsNullOrWhiteSpace(selectedVersionId))
            {
                rootVersion = await GetVersionByIdAsync(selectedVersionId);
                ValidateCompatibility(rootVersion, minecraftVersion, loader);
                if (!string.Equals(GetString(rootVersion, "project_id"), projectId,
                    StringComparison.OrdinalIgnoreCase))
                    throw new Exception("The selected version does not belong to this mod.");
            }
            else
            {
                rootVersion = await GetCompatibleVersionAsync(
                    projectId, minecraftVersion, loader);
            }

            await ResolveVersionAsync(
                rootVersion,
                projectId,
                projectTitle,
                minecraftVersion,
                loader,
                resolvedProjects,
                visiting,
                packages,
                reportProgress);

            if (packages.Count == 0)
                throw new Exception("No installable JAR files were found.");

            // Prevent two different mods from silently replacing each other's files.
            foreach (var group in packages.GroupBy(
                p => p.FileName,
                StringComparer.OrdinalIgnoreCase))
            {
                if (group.Select(p => p.Hash).Distinct(
                    StringComparer.OrdinalIgnoreCase).Count() > 1)
                {
                    throw new Exception(
                        $"Multiple mods require different files named '{group.Key}'. " +
                        "Installation was stopped to prevent a file conflict.");
                }
            }

            return await DownloadAndInstallAsync(
                packages,
                modsDirectory,
                reportProgress,
                confirmOverwrite);
        }

        private async Task ResolveVersionAsync(
            JsonElement version,
            string projectId,
            string projectTitle,
            string minecraftVersion,
            string loader,
            Dictionary<string, string> resolvedProjects,
            HashSet<string> visiting,
            List<InstallPackage> packages,
            Func<string, Task>? reportProgress)
        {
            string actualProjectId = GetString(version, "project_id");

            if (string.IsNullOrWhiteSpace(actualProjectId))
                actualProjectId = projectId;

            string versionId = GetString(version, "id");

            if (string.IsNullOrWhiteSpace(actualProjectId) ||
                string.IsNullOrWhiteSpace(versionId))
            {
                throw new Exception("Modrinth returned incomplete version information.");
            }

            if (resolvedProjects.TryGetValue(
                actualProjectId, out string? existingVersion))
            {
                if (!string.Equals(
                    existingVersion, versionId,
                    StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception(
                        $"Conflicting required versions were found for dependency " +
                        $"'{actualProjectId}'.");
                }

                return;
            }

            // Prevent dependency cycles.
            if (!visiting.Add(actualProjectId))
                return;

            try
            {
                // Resolve required dependencies before the mod that needs them.
                if (version.TryGetProperty(
                    "dependencies", out JsonElement dependencies) &&
                    dependencies.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement dependency in dependencies.EnumerateArray())
                    {
                        string dependencyType =
                            GetString(dependency, "dependency_type");

                        if (!dependencyType.Equals(
                            "required", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string dependencyProjectId =
                            GetString(dependency, "project_id");

                        string dependencyVersionId =
                            GetString(dependency, "version_id");

                        if (string.IsNullOrWhiteSpace(dependencyProjectId) &&
                            string.IsNullOrWhiteSpace(dependencyVersionId))
                        {
                            throw new Exception(
                                $"A required dependency of '{projectTitle}' " +
                                "has no project or version ID.");
                        }

                        JsonElement dependencyVersion;

                        if (!string.IsNullOrWhiteSpace(dependencyVersionId))
                        {
                            dependencyVersion = await GetVersionByIdAsync(
                                dependencyVersionId);

                            string actualDependencyProject =
                                GetString(dependencyVersion, "project_id");

                            if (string.IsNullOrWhiteSpace(dependencyProjectId))
                                dependencyProjectId = actualDependencyProject;

                            if (!string.Equals(
                                dependencyProjectId,
                                actualDependencyProject,
                                StringComparison.OrdinalIgnoreCase))
                            {
                                throw new Exception(
                                    "Modrinth returned a dependency whose project " +
                                    "does not match its pinned version.");
                            }

                            ValidateCompatibility(
                                dependencyVersion, minecraftVersion, loader);
                        }
                        else
                        {
                            dependencyVersion = await GetCompatibleVersionAsync(
                                dependencyProjectId, minecraftVersion, loader);
                        }

                        string dependencyName =
                            GetString(dependencyVersion, "name");

                        if (string.IsNullOrWhiteSpace(dependencyName))
                            dependencyName = dependencyProjectId;

                        await ResolveVersionAsync(
                            dependencyVersion,
                            dependencyProjectId,
                            dependencyName,
                            minecraftVersion,
                            loader,
                            resolvedProjects,
                            visiting,
                            packages,
                            reportProgress);
                    }
                }

                InstallPackage package = CreatePackage(
                    version,
                    actualProjectId,
                    projectTitle);

                packages.Add(package);
                resolvedProjects[actualProjectId] = versionId;

                await ReportAsync(
                    reportProgress,
                    $"Resolved {package.Title}.");
            }
            finally
            {
                visiting.Remove(actualProjectId);
            }
        }

        private async Task<JsonElement> GetCompatibleVersionAsync(
            string projectId,
            string minecraftVersion,
            string loader)
        {
            string loadersJson = Uri.EscapeDataString(
                JsonSerializer.Serialize(new[] { loader }));

            string versionsJson = Uri.EscapeDataString(
                JsonSerializer.Serialize(new[] { minecraftVersion }));

            string url =
                $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version" +
                $"?loaders={loadersJson}&game_versions={versionsJson}";

            using JsonDocument document = await GetJsonAsync(url);

            foreach (JsonElement version in document.RootElement.EnumerateArray())
            {
                if (GetString(version, "version_type") != "release")
                    continue;

                try
                {
                    ValidateCompatibility(version, minecraftVersion, loader);
                    _ = CreatePackage(version, projectId, "Dependency");
                    return version.Clone();
                }
                catch
                {
                    // Try the next stable compatible release.
                }
            }

            throw new Exception(
                $"No compatible stable release was found for dependency " +
                $"'{projectId}' on Minecraft {minecraftVersion} ({loader}).");
        }

        private async Task<JsonElement> GetVersionByIdAsync(string versionId)
        {
            string url =
                $"https://api.modrinth.com/v2/version/{Uri.EscapeDataString(versionId)}";

            using JsonDocument document = await GetJsonAsync(url);
            return document.RootElement.Clone();
        }

        private static void ValidateCompatibility(
            JsonElement version,
            string minecraftVersion,
            string loader)
        {
            if (!ContainsString(version, "game_versions", minecraftVersion))
            {
                throw new Exception(
                    $"A required dependency does not support Minecraft {minecraftVersion}.");
            }

            if (!ContainsString(version, "loaders", loader))
            {
                throw new Exception(
                    $"A required dependency does not support the {loader} loader.");
            }

            string environment = GetString(version, "environment");

            if (environment.Equals("client_only", StringComparison.OrdinalIgnoreCase) ||
                environment.Equals("singleplayer_only", StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception(
                    "A required dependency is marked as client-only and cannot be " +
                    "installed as a server mod.");
            }
        }

        private static InstallPackage CreatePackage(
            JsonElement version,
            string projectId,
            string title)
        {
            if (!version.TryGetProperty("files", out JsonElement files) ||
                files.ValueKind != JsonValueKind.Array)
            {
                throw new Exception($"Modrinth did not provide files for '{title}'.");
            }

            JsonElement? selectedFile = null;
            JsonElement? fallbackFile = null;

            foreach (JsonElement file in files.EnumerateArray())
            {
                string candidateName = GetString(file, "filename");

                if (!candidateName.EndsWith(
                    ".jar", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool primary =
                    file.TryGetProperty("primary", out JsonElement primaryValue) &&
                    primaryValue.ValueKind == JsonValueKind.True;

                if (primary)
                {
                    selectedFile = file.Clone();
                    break;
                }

                fallbackFile ??= file.Clone();
            }

            selectedFile ??= fallbackFile;

            if (!selectedFile.HasValue)
                throw new Exception($"No JAR file was available for '{title}'.");

            JsonElement chosen = selectedFile.Value;

            string fileName = GetString(chosen, "filename");
            string fileUrl = GetString(chosen, "url");

            if (string.IsNullOrWhiteSpace(fileName) ||
                Path.GetFileName(fileName) != fileName ||
                !fileName.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception($"Modrinth returned an invalid filename for '{title}'.");
            }

            if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out Uri? uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !uri.Host.Equals(
                    "cdn.modrinth.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception($"The download URL for '{title}' was not trusted.");
            }

            if (!chosen.TryGetProperty("hashes", out JsonElement hashes))
                throw new Exception($"No verification hash was provided for '{title}'.");

            string hash = GetString(hashes, "sha512");
            string algorithm = "sha512";

            if (string.IsNullOrWhiteSpace(hash))
            {
                hash = GetString(hashes, "sha1");
                algorithm = "sha1";
            }

            if (string.IsNullOrWhiteSpace(hash))
                throw new Exception($"No supported hash was provided for '{title}'.");

            return new InstallPackage
            {
                ProjectId = projectId,
                VersionId = GetString(version, "id"),
                Title = title,
                FileName = fileName,
                Url = uri,
                Hash = hash,
                HashAlgorithm = algorithm
            };
        }

        private async Task<ModrinthInstallResult> DownloadAndInstallAsync(
            List<InstallPackage> packages,
            string modsDirectory,
            Func<string, Task>? reportProgress,
            Func<string, Task<bool>>? confirmOverwrite)
        {
            Directory.CreateDirectory(modsDirectory);

            string stagingDirectory = Path.Combine(
                modsDirectory,
                ".blockhost-staging-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(stagingDirectory);

            List<StagedPackage> staged = new();
            List<StagedPackage> pending = new();
            List<string> alreadyPresent = new();
            List<CommittedFile> committed = new();

            try
            {
                // Download and verify everything before changing the mods folder.
                for (int i = 0; i < packages.Count; i++)
                {
                    InstallPackage package = packages[i];

                    await ReportAsync(
                        reportProgress,
                        $"Downloading {package.Title} ({i + 1}/{packages.Count})...");

                    string stagedPath = Path.Combine(
                        stagingDirectory, $"{i:D4}.jar");

                    using HttpResponseMessage response = await httpClient.GetAsync(
                        package.Url,
                        HttpCompletionOption.ResponseHeadersRead);

                    response.EnsureSuccessStatusCode();

                    await using (Stream source =
                        await response.Content.ReadAsStreamAsync())
                    await using (FileStream destination = new(
                        stagedPath, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None))
                    {
                        await source.CopyToAsync(destination);
                    }

                    await ReportAsync(
                        reportProgress,
                        $"Verifying {package.Title}...");

                    string actualHash = await ComputeHashAsync(
                        stagedPath, package.HashAlgorithm);

                    if (!actualHash.Equals(
                        package.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new Exception(
                            $"Hash verification failed for {package.Title}. " +
                            "The file was not installed.");
                    }

                    staged.Add(new StagedPackage
                    {
                        Package = package,
                        StagedPath = stagedPath,
                        DestinationPath = Path.Combine(
                            modsDirectory, package.FileName)
                    });
                }

                // Ask about every replacement before installing any files.
                foreach (StagedPackage item in staged)
                {
                    if (!File.Exists(item.DestinationPath))
                    {
                        pending.Add(item);
                        continue;
                    }

                    string existingHash = await ComputeHashAsync(
                        item.DestinationPath,
                        item.Package.HashAlgorithm);

                    if (existingHash.Equals(
                        item.Package.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        alreadyPresent.Add(item.Package.FileName);
                        continue;
                    }

                    bool overwrite = confirmOverwrite != null &&
                        await confirmOverwrite(item.Package.FileName);

                    if (!overwrite)
                        throw new OperationCanceledException(
                            "Installation cancelled. No mod files were changed.");

                    pending.Add(item);
                }

                // Commit the verified files. Keep backups for replaced files.
                foreach (StagedPackage item in pending)
                {
                    string? backupPath = null;

                    if (File.Exists(item.DestinationPath))
                    {
                        backupPath = item.DestinationPath +
                            ".backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") +
                            "-" + Guid.NewGuid().ToString("N");

                        File.Move(item.DestinationPath, backupPath);
                    }

                    try
                    {
                        File.Move(item.StagedPath, item.DestinationPath);

                        committed.Add(new CommittedFile
                        {
                            DestinationPath = item.DestinationPath,
                            BackupPath = backupPath
                        });
                    }
                    catch
                    {
                        if (backupPath != null && File.Exists(backupPath))
                            File.Move(backupPath, item.DestinationPath);

                        throw;
                    }
                }

                return new ModrinthInstallResult
                {
                    InstalledFiles = pending
                        .Select(p => p.Package.FileName).ToList(),
                    AlreadyPresentFiles = alreadyPresent,
                    MainFileName = packages[^1].FileName,
                    MainProjectId = packages[^1].ProjectId,
                    MainVersionId = packages[^1].VersionId,
                    DependencyFiles = packages.Take(Math.Max(0, packages.Count - 1))
                        .Select(p => p.FileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    DependencyMods = packages.Take(Math.Max(0, packages.Count - 1))
                        .Select(p => new ModrinthInstalledDependency
                        {
                            ProjectId = p.ProjectId,
                            VersionId = p.VersionId,
                            Title = p.Title,
                            FileName = p.FileName
                        })
                        .GroupBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First()).ToList(),
                    Files = packages.Select((p, index) => new ModrinthInstalledFile
                    {
                        ProjectId = p.ProjectId,
                        VersionId = p.VersionId,
                        Title = p.Title,
                        FileName = p.FileName,
                        IsRoot = index == packages.Count - 1
                    }).ToList(),
                    DependencyCount = Math.Max(0, packages.Count - 1)
                };
            }
            catch
            {
                // Roll back files if a commit fails partway through.
                foreach (CommittedFile item in committed.AsEnumerable().Reverse())
                {
                    try
                    {
                        if (File.Exists(item.DestinationPath))
                            File.Delete(item.DestinationPath);

                        if (item.BackupPath != null &&
                            File.Exists(item.BackupPath))
                        {
                            File.Move(item.BackupPath, item.DestinationPath);
                        }
                    }
                    catch
                    {
                        // Preserve any remaining backup if Windows prevents rollback.
                    }
                }

                throw;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stagingDirectory))
                        Directory.Delete(stagingDirectory, true);
                }
                catch
                {
                    // Keep the staging folder if Windows prevents cleanup.
                }
            }
        }

        private static async Task<JsonDocument> GetJsonAsync(string url)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("BlockHost/2.0");
            request.Headers.Accept.ParseAdd("application/json");

            using HttpResponseMessage response = await httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            await using Stream stream = await response.Content.ReadAsStreamAsync();
            return await JsonDocument.ParseAsync(stream);
        }

        private static async Task<string> ComputeHashAsync(
            string path, string algorithm)
        {
            await using FileStream stream = File.OpenRead(path);

            byte[] hash = algorithm == "sha512"
                ? await SHA512.HashDataAsync(stream)
                : await SHA1.HashDataAsync(stream);

            return Convert.ToHexString(hash);
        }

        private static bool ContainsString(
            JsonElement element, string property, string expected)
        {
            return element.TryGetProperty(property, out JsonElement array) &&
                array.ValueKind == JsonValueKind.Array &&
                array.EnumerateArray().Any(item =>
                    item.ValueKind == JsonValueKind.String &&
                    string.Equals(
                        item.GetString(), expected,
                        StringComparison.OrdinalIgnoreCase));
        }

        private static string GetString(
            JsonElement element, string property)
        {
            return element.TryGetProperty(property, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        }

        private static Task ReportAsync(
            Func<string, Task>? callback, string message)
        {
            return callback?.Invoke(message) ?? Task.CompletedTask;
        }

        private sealed class InstallPackage
        {
            public string ProjectId { get; set; } = "";
            public string VersionId { get; set; } = "";
            public string Title { get; set; } = "";
            public string FileName { get; set; } = "";
            public Uri Url { get; set; } = null!;
            public string Hash { get; set; } = "";
            public string HashAlgorithm { get; set; } = "";
        }

        private sealed class StagedPackage
        {
            public InstallPackage Package { get; set; } = null!;
            public string StagedPath { get; set; } = "";
            public string DestinationPath { get; set; } = "";
        }

        private sealed class CommittedFile
        {
            public string DestinationPath { get; set; } = "";
            public string? BackupPath { get; set; }
        }
    }

    public sealed class ModrinthInstallResult
    {
        public List<string> InstalledFiles { get; set; } = new();
        public List<string> AlreadyPresentFiles { get; set; } = new();
        public string MainFileName { get; set; } = "";
        public string MainProjectId { get; set; } = "";
        public string MainVersionId { get; set; } = "";
        public List<string> DependencyFiles { get; set; } = new();
        public List<ModrinthInstalledDependency> DependencyMods { get; set; } = new();
        public List<ModrinthInstalledFile> Files { get; set; } = new();
        public int DependencyCount { get; set; }
    }

    public sealed class ModrinthInstalledDependency
    {
        public string ProjectId { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string Title { get; set; } = "";
        public string FileName { get; set; } = "";
    }

    public sealed class ModrinthInstalledFile
    {
        public string ProjectId { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string Title { get; set; } = "";
        public string FileName { get; set; } = "";
        public bool IsRoot { get; set; }
    }
}
