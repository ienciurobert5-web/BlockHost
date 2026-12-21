
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace BlockHost.Services
{
    public static class BlockSyncManifestService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        public static async Task<BlockSyncManifest> GenerateAsync(
            string serverFolder,
            string serverName,
            string software,
            string minecraftVersion)
        {
            if (!Directory.Exists(serverFolder))
                throw new DirectoryNotFoundException("The server folder does not exist.");

            string serverId = GetOrCreateServerId(serverFolder);

            string modsFolder = Path.Combine(serverFolder, "mods");
            Directory.CreateDirectory(modsFolder);

            Dictionary<string, ManifestModMetadata> installedMetadata =
                ReadInstalledModMetadata(serverFolder);

            BlockSyncManifest manifest = new()
            {
                ServerId = serverId,
                ServerName = serverName,
                Software = software,
                MinecraftVersion = minecraftVersion,
                LoaderVersion = ReadServerInfoValue(
                    serverFolder, "Fabric Loader Version"),
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                Mods = new List<BlockSyncMod>()
            };

            string[] modFiles = Directory.GetFiles(
                modsFolder, "*.jar", SearchOption.TopDirectoryOnly);

            foreach (string file in modFiles.OrderBy(
                Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                FileInfo info = new(file);

                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                await using FileStream stream = new(
                    file,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read);

                byte[] hash = await SHA256.HashDataAsync(stream);

                installedMetadata.TryGetValue(info.Name, out ManifestModMetadata? metadata);

                manifest.Mods.Add(new BlockSyncMod
                {
                    FileName = info.Name,
                    SizeBytes = info.Length,
                    Sha256 = Convert.ToHexString(hash).ToLowerInvariant(),
                    ProjectId = metadata?.ProjectId ?? "",
                    VersionId = metadata?.VersionId ?? "",
                    Title = metadata?.Title ?? Path.GetFileNameWithoutExtension(info.Name),
                    Dependencies = metadata?.Dependencies ?? new List<BlockSyncDependency>(),
                    ClientPolicy = "unclassified"
                });
            }

            string manifestPath = Path.Combine(
                serverFolder, "blocksync-manifest.json");

            string temporaryPath = manifestPath + "." +
                Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                await using (FileStream output = new(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None))
                {
                    await JsonSerializer.SerializeAsync(
                        output, manifest, JsonOptions);

                    await output.FlushAsync();
                }

                File.Move(temporaryPath, manifestPath, true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }

            return manifest;
        }

        private static Dictionary<string, ManifestModMetadata> ReadInstalledModMetadata(string serverFolder)
        {
            Dictionary<string, ManifestModMetadata> result =
                new(StringComparer.OrdinalIgnoreCase);

            string registryPath = Path.Combine(serverFolder, ".blockhost-installed-mods.json");
            if (!File.Exists(registryPath))
                return result;

            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(registryPath));
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    return result;

                foreach (JsonElement record in document.RootElement.EnumerateArray())
                {
                    string projectId = ReadJsonString(record, "ProjectId");
                    string versionId = ReadJsonString(record, "VersionId");
                    string title = ReadJsonString(record, "Title");
                    string mainFile = ReadJsonString(record, "MainFile");
                    if (!string.IsNullOrWhiteSpace(mainFile) && Path.GetFileName(mainFile) == mainFile)
                    {
                        if (!result.TryGetValue(mainFile, out ManifestModMetadata? rootMetadata))
                        {
                            rootMetadata = new ManifestModMetadata();
                            result[mainFile] = rootMetadata;
                        }
                        rootMetadata.ProjectId = projectId;
                        rootMetadata.VersionId = versionId;
                        rootMetadata.Title = title;

                        if (record.TryGetProperty("DependencyMods", out JsonElement dependencyMods) &&
                            dependencyMods.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement dependency in dependencyMods.EnumerateArray())
                            {
                                string dependencyFile = ReadJsonString(dependency, "FileName");
                                if (string.IsNullOrWhiteSpace(dependencyFile) || Path.GetFileName(dependencyFile) != dependencyFile)
                                    continue;

                                string dependencyProject = ReadJsonString(dependency, "ProjectId");
                                string dependencyVersion = ReadJsonString(dependency, "VersionId");
                                string dependencyTitle = ReadJsonString(dependency, "Title");

                                if (!result.TryGetValue(dependencyFile, out ManifestModMetadata? dependencyMetadata))
                                {
                                    dependencyMetadata = new ManifestModMetadata();
                                    result[dependencyFile] = dependencyMetadata;
                                }

                                // Keep metadata already associated with a dependency's own root record.
                                if (string.IsNullOrWhiteSpace(dependencyMetadata.ProjectId))
                                    dependencyMetadata.ProjectId = dependencyProject;
                                if (string.IsNullOrWhiteSpace(dependencyMetadata.VersionId))
                                    dependencyMetadata.VersionId = dependencyVersion;
                                if (string.IsNullOrWhiteSpace(dependencyMetadata.Title))
                                    dependencyMetadata.Title = dependencyTitle;

                                rootMetadata.Dependencies.Add(new BlockSyncDependency
                                {
                                    ProjectId = dependencyProject,
                                    VersionId = dependencyVersion,
                                    Title = dependencyTitle,
                                    FileName = dependencyFile
                                });
                            }
                        }
                    }
                }
            }
            catch
            {
                // A missing or older registry must not prevent hashing the real mods folder.
            }

            foreach (ManifestModMetadata metadata in result.Values)
            {
                metadata.Dependencies = metadata.Dependencies
                    .GroupBy(d => d.FileName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First()).ToList();
            }

            return result;
        }

        private static string ReadJsonString(JsonElement element, string propertyName)
        {
            return element.TryGetProperty(propertyName, out JsonElement value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        }

        private sealed class ManifestModMetadata
        {
            public string ProjectId { get; set; } = "";
            public string VersionId { get; set; } = "";
            public string Title { get; set; } = "";
            public List<BlockSyncDependency> Dependencies { get; set; } = new();
        }

        private static string GetOrCreateServerId(string serverFolder)
        {
            string metadataFolder = Path.Combine(
                serverFolder, ".blocksync");

            Directory.CreateDirectory(metadataFolder);

            string idPath = Path.Combine(
                metadataFolder, "server-id.txt");

            if (File.Exists(idPath))
            {
                string savedId = File.ReadAllText(idPath).Trim();

                if (Guid.TryParse(savedId, out Guid existingId))
                    return existingId.ToString("D");
            }

            string newId = Guid.NewGuid().ToString("D");

            File.WriteAllText(idPath, newId);

            return newId;
        }

        private static string ReadServerInfoValue(
            string serverFolder, string key)
        {
            string infoPath = Path.Combine(
                serverFolder, "server-info.txt");

            if (!File.Exists(infoPath))
                return "";

            foreach (string line in File.ReadAllLines(infoPath))
            {
                int separator = line.IndexOf(':');

                if (separator <= 0)
                    continue;

                string name = line[..separator].Trim();

                if (name.Equals(key, StringComparison.OrdinalIgnoreCase))
                    return line[(separator + 1)..].Trim();
            }

            return "";
        }
    }

    public sealed class BlockSyncManifest
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; } = 1;

        [JsonPropertyName("serverId")]
        public string ServerId { get; set; } = "";

        [JsonPropertyName("serverName")]
        public string ServerName { get; set; } = "";

        [JsonPropertyName("software")]
        public string Software { get; set; } = "";

        [JsonPropertyName("minecraftVersion")]
        public string MinecraftVersion { get; set; } = "";

        [JsonPropertyName("loaderVersion")]
        public string LoaderVersion { get; set; } = "";

        [JsonPropertyName("generatedAtUtc")]
        public DateTimeOffset GeneratedAtUtc { get; set; }

        [JsonPropertyName("mods")]
        public List<BlockSyncMod> Mods { get; set; } = new();
    }

    public sealed class BlockSyncMod
    {
        [JsonPropertyName("fileName")]
        public string FileName { get; set; } = "";

        [JsonPropertyName("sizeBytes")]
        public long SizeBytes { get; set; }

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = "";

        [JsonPropertyName("projectId")]
        public string ProjectId { get; set; } = "";

        [JsonPropertyName("versionId")]
        public string VersionId { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("dependencies")]
        public List<BlockSyncDependency> Dependencies { get; set; } = new();

        [JsonPropertyName("clientPolicy")]
        public string ClientPolicy { get; set; } = "unclassified";
    }

    public sealed class BlockSyncDependency
    {
        [JsonPropertyName("projectId")]
        public string ProjectId { get; set; } = "";

        [JsonPropertyName("versionId")]
        public string VersionId { get; set; } = "";

        [JsonPropertyName("title")]
        public string Title { get; set; } = "";

        [JsonPropertyName("fileName")]
        public string FileName { get; set; } = "";
    }
}
