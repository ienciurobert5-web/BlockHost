
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace BlockHost.Services
{
    public sealed class ModrinthPluginInstaller
    {
        private static readonly HttpClient httpClient = new()
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        static ModrinthPluginInstaller()
        {
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
                "BlockHost/1.0 (https://github.com/)");
        }

        public async Task<ModrinthPluginInstallResult> InstallAsync(
            string projectId,
            string projectTitle,
            string minecraftVersion,
            string pluginsDirectory,
            string selectedVersionId,
            Action<string>? reportProgress = null,
            Func<string, Task<bool>>? confirmOverwrite = null)
        {
            if (string.IsNullOrWhiteSpace(projectId) ||
                string.IsNullOrWhiteSpace(minecraftVersion) ||
                string.IsNullOrWhiteSpace(pluginsDirectory) ||
                string.IsNullOrWhiteSpace(selectedVersionId))
            {
                throw new ArgumentException("Missing plugin installation information.");
            }

            Directory.CreateDirectory(pluginsDirectory);

            string stagingDirectory = Path.Combine(
                pluginsDirectory,
                ".blockhost-staging-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(stagingDirectory);

            try
            {
                reportProgress?.Invoke("Checking plugin compatibility...");

                var packages = new List<PluginPackage>();
                var visitedProjects = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

                await ResolvePluginAsync(
                    projectId,
                    projectTitle,
                    selectedVersionId,
                    minecraftVersion,
                    packages,
                    visitedProjects,
                    true);

                if (packages.Count == 0)
                    throw new InvalidOperationException(
                        "No compatible plugin files were found.");

                reportProgress?.Invoke(
                    $"Preparing {packages.Count} plugin file(s)...");

                // Make sure two dependencies do not provide conflicting
                // files with the same filename.
                var duplicateNames = packages
                    .GroupBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Select(p => p.ProjectId)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                    .ToList();

                if (duplicateNames.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Multiple plugins require a file with the same name: " +
                        string.Join(", ", duplicateNames.Select(g => g.Key)));
                }

                // Download and verify everything before touching existing files.
                for (int i = 0; i < packages.Count; i++)
                {
                    PluginPackage package = packages[i];

                    reportProgress?.Invoke(
                        $"Downloading {package.FileName} ({i + 1}/{packages.Count})...");

                    string stagedPath = Path.Combine(
                        stagingDirectory, package.FileName);

                    using HttpResponseMessage response =
                        await httpClient.GetAsync(
                            package.DownloadUrl,
                            HttpCompletionOption.ResponseHeadersRead);

                    response.EnsureSuccessStatusCode();

                    await using (FileStream output = new(
                        stagedPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None))
                    {
                        await response.Content.CopyToAsync(output);
                    }

                    await VerifyFileAsync(stagedPath, package);
                    package.StagedPath = stagedPath;
                }

                // Identify existing files that would be replaced.
                List<PluginPackage> conflicts = packages
                    .Where(p => File.Exists(Path.Combine(
                        pluginsDirectory, p.FileName)))
                    .ToList();

                if (conflicts.Count > 0)
                {
                    string conflictMessage =
                        "The following plugin files already exist:\n\n" +
                        string.Join("\n", conflicts.Select(p => p.FileName)) +
                        "\n\nDo you want to replace them?";

                    if (confirmOverwrite == null ||
                        !await confirmOverwrite(conflictMessage))
                    {
                        throw new OperationCanceledException(
                            "Plugin installation was cancelled.");
                    }
                }

                // Commit only after every download has passed verification.
                reportProgress?.Invoke("Installing plugins...");

                string backupDirectory = Path.Combine(
                    stagingDirectory, "backups");

                Directory.CreateDirectory(backupDirectory);

                var backups = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);

                var committedFiles = new List<string>();

                try
                {
                    foreach (PluginPackage package in packages)
                    {
                        string destination = Path.Combine(
                            pluginsDirectory, package.FileName);

                        if (File.Exists(destination))
                        {
                            string backupPath = Path.Combine(
                                backupDirectory, package.FileName);

                            File.Move(destination, backupPath);
                            backups[destination] = backupPath;
                        }

                        File.Move(package.StagedPath, destination);
                        committedFiles.Add(destination);
                    }
                }
                catch
                {
                    // Remove newly installed files.
                    foreach (string file in committedFiles)
                    {
                        try
                        {
                            if (File.Exists(file))
                                File.Delete(file);
                        }
                        catch
                        {
                            // Continue attempting to restore other files.
                        }
                    }

                    // Restore files that existed before installation.
                    foreach (var backup in backups)
                    {
                        try
                        {
                            if (File.Exists(backup.Value))
                            {
                                if (File.Exists(backup.Key))
                                    File.Delete(backup.Key);

                                File.Move(backup.Value, backup.Key);
                            }
                        }
                        catch
                        {
                            // Preserve remaining backups for manual recovery.
                        }
                    }

                    throw;
                }

                reportProgress?.Invoke("Plugin installation complete.");

                PluginPackage mainPackage = packages[0];

                return new ModrinthPluginInstallResult
                {
                    MainProjectId = mainPackage.ProjectId,
                    MainVersionId = mainPackage.VersionId,
                    MainFileName = mainPackage.FileName,
                    InstalledFiles = packages.Select(p => p.FileName).ToList(),
                    DependencyPlugins = packages
                        .Skip(1)
                        .Select(p => new ModrinthInstalledPluginDependency
                        {
                            ProjectId = p.ProjectId,
                            VersionId = p.VersionId,
                            Title = p.Title,
                            FileName = p.FileName
                        })
                        .ToList()
                };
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
                    // Do not hide the original installation error.
                }
            }
        }

        private async Task ResolvePluginAsync(
            string projectId,
            string projectTitle,
            string? selectedVersionId,
            string minecraftVersion,
            List<PluginPackage> packages,
            HashSet<string> visitedProjects,
            bool isRoot)
        {
            if (!visitedProjects.Add(projectId))
                return;

            JsonDocument projectDocument =
                await GetJsonAsync(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}");

            using (projectDocument)
            {
                JsonElement project = projectDocument.RootElement;

                projectTitle = GetString(project, "title") ?? projectTitle;
            }

            JsonDocument versionDocument;

            if (!string.IsNullOrWhiteSpace(selectedVersionId))
            {
                versionDocument = await GetJsonAsync(
                    $"https://api.modrinth.com/v2/version/{Uri.EscapeDataString(selectedVersionId)}");
            }
            else
            {
                string query =
                    "?loaders=" + Uri.EscapeDataString("[\"paper\"]") +
                    "&game_versions=" + Uri.EscapeDataString(
                        JsonSerializer.Serialize(new[] { minecraftVersion }));

                versionDocument = await GetJsonAsync(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version{query}");
            }

            using (versionDocument)
            {
                JsonElement version;

                if (versionDocument.RootElement.ValueKind == JsonValueKind.Array)
                {
                    version = versionDocument.RootElement
                        .EnumerateArray()
                        .FirstOrDefault();

                    if (version.ValueKind == JsonValueKind.Undefined)
                    {
                        throw new InvalidOperationException(
                            $"No compatible version was found for {projectTitle}.");
                    }
                }
                else
                {
                    version = versionDocument.RootElement;
                }

                string actualProjectId = GetString(version, "project_id") ?? "";

                if (!string.Equals(
                    actualProjectId, projectId,
                    StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "The selected plugin version does not belong to the selected project.");
                }

                bool supportsPaper = version
                    .GetProperty("loaders")
                    .EnumerateArray()
                    .Any(x => string.Equals(
                        x.GetString(), "paper",
                        StringComparison.OrdinalIgnoreCase));

                bool supportsMinecraft = version
                    .GetProperty("game_versions")
                    .EnumerateArray()
                    .Any(x => string.Equals(
                        x.GetString(), minecraftVersion,
                        StringComparison.OrdinalIgnoreCase));

                if (!supportsPaper || !supportsMinecraft)
                {
                    throw new InvalidOperationException(
                        $"{projectTitle} does not support Paper on Minecraft {minecraftVersion}.");
                }

                string versionId = GetString(version, "id") ?? "";

                if (string.IsNullOrWhiteSpace(versionId))
                    throw new InvalidOperationException(
                        $"Could not identify the selected version of {projectTitle}.");

                JsonElement files = version.GetProperty("files");

                JsonElement file = files.EnumerateArray()
                    .FirstOrDefault(f =>
                        f.TryGetProperty("primary", out JsonElement primary) &&
                        primary.ValueKind == JsonValueKind.True);

                if (file.ValueKind == JsonValueKind.Undefined)
                    file = files.EnumerateArray().FirstOrDefault();

                if (file.ValueKind == JsonValueKind.Undefined)
                    throw new InvalidOperationException(
                        $"{projectTitle} has no downloadable files.");

                string fileName = GetString(file, "filename") ?? "";
                string downloadUrl = GetString(file, "url") ?? "";

                ValidateFile(fileName, downloadUrl);

                JsonElement hashes = file.GetProperty("hashes");

                string sha512 = GetString(hashes, "sha512") ?? "";
                string sha1 = GetString(hashes, "sha1") ?? "";

                if (string.IsNullOrWhiteSpace(sha512) &&
                    string.IsNullOrWhiteSpace(sha1))
                {
                    throw new InvalidOperationException(
                        $"{projectTitle} does not provide a supported file hash.");
                }

                if (!packages.Any(p =>
                    string.Equals(p.ProjectId, projectId,
                        StringComparison.OrdinalIgnoreCase)))
                {
                    packages.Add(new PluginPackage
                    {
                        ProjectId = projectId,
                        VersionId = versionId,
                        Title = projectTitle,
                        FileName = fileName,
                        DownloadUrl = downloadUrl,
                        Sha512 = sha512,
                        Sha1 = sha1
                    });
                }

                // Resolve required dependencies only.
                if (version.TryGetProperty(
                    "dependencies", out JsonElement dependencies) &&
                    dependencies.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement dependency in dependencies.EnumerateArray())
                    {
                        string dependencyType =
                            GetString(dependency, "dependency_type") ?? "";

                        if (!string.Equals(
                            dependencyType, "required",
                            StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string dependencyProjectId =
                            GetString(dependency, "project_id") ?? "";

                        string dependencyVersionId =
                            GetString(dependency, "version_id") ?? "";

                        if (string.IsNullOrWhiteSpace(dependencyProjectId) &&
                            string.IsNullOrWhiteSpace(dependencyVersionId))
                        {
                            throw new InvalidOperationException(
                                $"A required dependency of {projectTitle} cannot be identified.");
                        }

                        if (string.IsNullOrWhiteSpace(dependencyProjectId))
                        {
                            using JsonDocument dependencyVersion =
                                await GetJsonAsync(
                                    $"https://api.modrinth.com/v2/version/{Uri.EscapeDataString(dependencyVersionId)}");

                            dependencyProjectId = GetString(
                                dependencyVersion.RootElement, "project_id") ?? "";
                        }

                        if (string.IsNullOrWhiteSpace(dependencyProjectId))
                        {
                            throw new InvalidOperationException(
                                $"A required dependency of {projectTitle} could not be resolved.");
                        }

                        await ResolvePluginAsync(
                            dependencyProjectId,
                            dependencyProjectId,
                            string.IsNullOrWhiteSpace(dependencyVersionId)
                                ? null : dependencyVersionId,
                            minecraftVersion,
                            packages,
                            visitedProjects,
                            false);
                    }
                }
            }
        }

        private static async Task<JsonDocument> GetJsonAsync(string url)
        {
            using HttpResponseMessage response =
                await httpClient.GetAsync(url);

            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync();

            return JsonDocument.Parse(json);
        }

        private static void ValidateFile(
            string fileName,
            string downloadUrl)
        {
            if (string.IsNullOrWhiteSpace(fileName) ||
                Path.GetFileName(fileName) != fileName ||
                !fileName.EndsWith(".jar",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Invalid plugin filename: {fileName}");
            }

            if (!Uri.TryCreate(
                downloadUrl, UriKind.Absolute, out Uri? uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(
                    uri.Host, "cdn.modrinth.com",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The plugin download URL is not a trusted Modrinth CDN URL.");
            }
        }

        private static async Task VerifyFileAsync(
            string filePath,
            PluginPackage package)
        {
            await using FileStream stream = File.OpenRead(filePath);

            if (!string.IsNullOrWhiteSpace(package.Sha512))
            {
                byte[] hash = await SHA512.HashDataAsync(stream);
                string actual = Convert.ToHexString(hash).ToLowerInvariant();

                if (!string.Equals(
                    actual, package.Sha512,
                    StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"SHA-512 verification failed for {package.FileName}.");
                }
            }
            else
            {
                stream.Position = 0;

                byte[] hash = await SHA1.HashDataAsync(stream);
                string actual = Convert.ToHexString(hash).ToLowerInvariant();

                if (!string.Equals(
                    actual, package.Sha1,
                    StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"SHA-1 verification failed for {package.FileName}.");
                }
            }
        }

        private static string? GetString(
            JsonElement element,
            string propertyName)
        {
            return element.TryGetProperty(
                propertyName, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }

        private sealed class PluginPackage
        {
            public string ProjectId { get; set; } = "";
            public string VersionId { get; set; } = "";
            public string Title { get; set; } = "";
            public string FileName { get; set; } = "";
            public string DownloadUrl { get; set; } = "";
            public string Sha512 { get; set; } = "";
            public string Sha1 { get; set; } = "";
            public string StagedPath { get; set; } = "";
        }
    }

    public sealed class ModrinthPluginInstallResult
    {
        public string MainProjectId { get; set; } = "";
        public string MainVersionId { get; set; } = "";
        public string MainFileName { get; set; } = "";

        public List<string> InstalledFiles { get; set; } = new();

        public List<ModrinthInstalledPluginDependency>
            DependencyPlugins
        { get; set; } = new();
    }

    public sealed class ModrinthInstalledPluginDependency
    {
        public string ProjectId { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string Title { get; set; } = "";
        public string FileName { get; set; } = "";
    }
}
