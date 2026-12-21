using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;
using System.Collections.ObjectModel;
using BlockHost.Services;
using System.Xml.Linq;

namespace BlockHost
{
    public partial class MainWindow : Window
    {
        private Button[] navigationButtons = Array.Empty<Button>();
        private bool isInitialized;
        private bool isLoadingVersions;
        private bool isInstalling;
        private ServerEntry? selectedServer;
        private string? currentFilesDirectory;
        private string? pendingServerIconPath;
        private bool removeServerIconRequested;

        private readonly Dictionary<string, Process> runningServerProcesses =
            new(StringComparer.OrdinalIgnoreCase);

        private enum ServerRuntimeStatus
        {
            Offline,
            Starting,
            Online,
            Stopping
        }

        private readonly Dictionary<string, ServerRuntimeStatus> serverStatuses =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, int> serverPlayerCounts =
            new(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, int> automaticListRequests =
            new(StringComparer.OrdinalIgnoreCase);

        private string? currentPlayerManagementSection;

        private readonly Dictionary<string, ObservableCollection<string>>
            playerManagementEntries = new()
            {
                ["Whitelist"] = new ObservableCollection<string>(),
                ["OP"] = new ObservableCollection<string>(),
                ["Banned"] = new ObservableCollection<string>(),
                ["IPBanned"] = new ObservableCollection<string>()
            };

        private void WhitelistPlayersButton_Click(
            object sender, RoutedEventArgs e)
        {
            ShowPlayerManagementList("whitelist");
        }

        private void OpPlayersButton_Click(
            object sender, RoutedEventArgs e)
        {
            ShowPlayerManagementList("ops");
        }

        private void BannedPlayersButton_Click(
            object sender, RoutedEventArgs e)
        {
            ShowPlayerManagementList("banned-players");
        }

        private void IpBannedPlayersButton_Click(
            object sender, RoutedEventArgs e)
        {
            ShowPlayerManagementList("banned-ips");
        }

        // Re-query Minecraft periodically so the displayed count stays accurate
        // even if a join/leave log message is missed.
        private readonly System.Windows.Threading.DispatcherTimer playerCountTimer = new()
        {
            Interval = TimeSpan.FromSeconds(5)
        };

        private readonly Dictionary<string, Queue<string>> consoleHistory =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly HttpClient httpClient = new()
        {
            Timeout = TimeSpan.FromMinutes(10)
        };

        static MainWindow()
        {
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
                "BlockHost/1.0 (https://github.com/ienciurobert5-web/BlockHost)");
        }

        private readonly ObservableCollection<ModrinthProject> modrinthProjects = new();
        private readonly ObservableCollection<ModrinthPlugin> modrinthPlugins = new();
        private bool isSearchingPlugins;
        private bool pluginSearchPending;

        private readonly System.Windows.Threading.DispatcherTimer pluginSearchDebounceTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };
        private bool isSearchingMods;
        private bool modSearchPending;
        private readonly System.Windows.Threading.DispatcherTimer modSearchDebounceTimer = new()
        {
            Interval = TimeSpan.FromMilliseconds(400)
        };

        private string ServersDirectory => GetServersDirectory();

        // Java runtimes are stored in the current user's Local AppData folder.
        // The application may be installed under Program Files, which is not
        // writable by standard users. Local AppData is writable without admin rights.
        private string JavaRuntimesDirectory =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "BlockHost", "Runtimes", "Java");

        private void OptionsLaunchTypeBox_SelectionChanged(
    object sender,
    SelectionChangedEventArgs e)
        {
            if (OptionsLaunchArgumentsBox == null)
                return;

            bool argumentsSelected =
                OptionsLaunchTypeBox.SelectedItem is ComboBoxItem item &&
                item.Content?.ToString() == "Arguments";

            OptionsLaunchArgumentsBox.IsEnabled = argumentsSelected;
        }

        private void SaveServerLaunchSettings(
            string launchType,
            string launchArguments)
        {
            if (selectedServer == null)
                return;

            string infoPath = Path.Combine(
                selectedServer.FolderPath,
                "server-info.txt");

            List<string> lines = File.Exists(infoPath)
                ? File.ReadAllLines(infoPath).ToList()
                : new List<string>();

            bool launchTypeUpdated = false;
            bool launchArgumentsUpdated = false;

            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith(
                    "Launch Type:",
                    StringComparison.OrdinalIgnoreCase))
                {
                    if (!launchTypeUpdated)
                    {
                        lines[i] = $"Launch Type: {launchType}";
                        launchTypeUpdated = true;
                    }
                }
                else if (lines[i].StartsWith(
                    "Launch Arguments:",
                    StringComparison.OrdinalIgnoreCase))
                {
                    if (!launchArgumentsUpdated)
                    {
                        lines[i] = $"Launch Arguments: {launchArguments}";
                        launchArgumentsUpdated = true;
                    }
                }
            }

            if (!launchTypeUpdated)
                lines.Add($"Launch Type: {launchType}");

            if (!launchArgumentsUpdated)
                lines.Add($"Launch Arguments: {launchArguments}");

            File.WriteAllLines(infoPath, lines);

            selectedServer.LaunchType = launchType;
            selectedServer.LaunchArguments = launchArguments;
        }


        private List<string> SplitCommandLineArguments(string commandLine)
        {
            List<string> arguments = new();
            StringBuilder currentArgument = new();

            bool insideQuotes = false;
            bool argumentStarted = false;

            foreach (char character in commandLine)
            {
                if (character == '"')
                {
                    insideQuotes = !insideQuotes;
                    argumentStarted = true;
                }
                else if (char.IsWhiteSpace(character) && !insideQuotes)
                {
                    if (argumentStarted)
                    {
                        arguments.Add(currentArgument.ToString());
                        currentArgument.Clear();
                        argumentStarted = false;
                    }
                }
                else
                {
                    currentArgument.Append(character);
                    argumentStarted = true;
                }
            }

            if (insideQuotes)
                throw new FormatException(
                    "Launch arguments contain an unclosed quotation mark.");

            if (argumentStarted)
                arguments.Add(currentArgument.ToString());

            return arguments;
        }


        public MainWindow()
        {
            InitializeComponent();
            ModsResultsList.ItemsSource = modrinthProjects;
            PluginsResultsList.ItemsSource = modrinthPlugins;

            modSearchDebounceTimer.Tick += ModSearchDebounceTimer_Tick;
            pluginSearchDebounceTimer.Tick += PluginSearchDebounceTimer_Tick;

            if (FindName("SidebarVersionText") is TextBlock sidebarVersion)
            {
                sidebarVersion.Text = $"BlockHost • v{System.Reflection.Assembly
                    .GetExecutingAssembly()
                    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .Cast<System.Reflection.AssemblyInformationalVersionAttribute>()
                    .FirstOrDefault()?.InformationalVersion}";
            }

            if (FindName("VersionText") is TextBlock versionText)
            {
                versionText.Text = $"Version {typeof(MainWindow).Assembly
                    .GetName().Version}";
            }

            InitializeSettingsDetails();

            ChooseServerIconButton.Click += ChooseServerIconButton_Click;
            RemoveServerIconButton.Click += RemoveServerIconButton_Click;
            SaveOptionsButton.Click += SaveOptionsButton_Click;

            navigationButtons =
            [
                DashboardButton, ServersButton, CreateButton, ModsButton,
                NetworkingButton, BackupsButton, ArchivedButton, SettingsButton
            ];

            LocationBox.Text = ServersDirectory;
            SetActiveNavigation("Dashboard");
            isInitialized = true;
            LoadServers();
            LoadRecentlyStartedServers();
            _ = LoadVersionsAsync();
            UpdateDashboardOnlineCount();

            playerCountTimer.Tick += (_, _) => PollOnlineServerPlayerCounts();
            playerCountTimer.Start();
        }

        private async void AddPlayerEntryButton_Click(
            object sender, RoutedEventArgs e)
        {
            if (currentPlayerManagementSection == null || selectedServer == null)
                return;

            string entry = PlayerManagementInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(entry))
                return;

            try
            {
                switch (currentPlayerManagementSection)
                {
                    case "OP":
                    case "Whitelist":
                    case "Banned":
                        await AddPlayerAccountEntryAsync(entry, currentPlayerManagementSection);
                        break;

                    case "IPBanned":
                        AddIpBanEntry(entry);
                        break;
                }
            }
            catch (Exception ex)
            {
                ShowPlayerManagementMessage("Could not add entry: " + ex.Message, false);
            }
        }

        private async void RemovePlayerEntryButton_Click(
            object sender, RoutedEventArgs e)
        {
            if (currentPlayerManagementSection == null || selectedServer == null ||
                sender is not Button button || button.Tag is not string entry)
                return;

            try
            {
                switch (currentPlayerManagementSection)
                {
                    case "OP":
                    case "Whitelist":
                    case "Banned":
                        await RemovePlayerAccountEntryAsync(entry, currentPlayerManagementSection);
                        break;

                    case "IPBanned":
                        RemoveIpBanEntry(entry);
                        break;
                }
            }
            catch (Exception ex)
            {
                ShowPlayerManagementMessage("Could not remove entry: " + ex.Message, false);
            }
        }

        private void ShowPlayerManagementMessage(string message, bool success)
        {
            PlayerManagementSuccessText.Text = message;
            PlayerManagementSuccessText.Foreground = new SolidColorBrush(
                success ? Color.FromRgb(72, 217, 138) : Color.FromRgb(230, 107, 114));
            PlayerManagementSuccessText.Visibility = Visibility.Visible;
        }

        private string GetManagementFilePath(string fileName)
        {
            if (selectedServer == null)
                throw new InvalidOperationException("No server is selected.");

            return Path.Combine(selectedServer.FolderPath, fileName);
        }

        private List<T> ReadManagementFile<T>(string fileName) where T : class
        {
            string path = GetManagementFilePath(fileName);
            if (!File.Exists(path))
                return new List<T>();

            return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path))
                ?? new List<T>();
        }

        private void WriteManagementFile<T>(string fileName, List<T> entries) where T : class
        {
            string path = GetManagementFilePath(fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporaryPath = path + ".tmp";
            string json = JsonSerializer.Serialize(entries,
                new JsonSerializerOptions { WriteIndented = true });

            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, path, true);
        }

        private string GetManagementFileName(string section) => section switch
        {
            "OP" => "ops.json",
            "Whitelist" => "whitelist.json",
            "Banned" => "banned-players.json",
            "IPBanned" => "banned-ips.json",
            _ => throw new InvalidOperationException("Unknown player management section.")
        };

        private void LoadPlayerManagementEntries(string section)
        {
            try
            {
                ObservableCollection<string> visibleEntries = playerManagementEntries[section];
                visibleEntries.Clear();

                switch (section)
                {
                    case "OP":
                        foreach (OperatorEntry item in ReadManagementFile<OperatorEntry>("ops.json")
                            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                            AddVisibleEntry(visibleEntries, item.Name);
                        break;

                    case "Whitelist":
                        foreach (PlayerListEntry item in ReadManagementFile<PlayerListEntry>("whitelist.json")
                            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                            AddVisibleEntry(visibleEntries, item.Name);
                        break;

                    case "Banned":
                        foreach (BannedPlayerEntry item in ReadManagementFile<BannedPlayerEntry>("banned-players.json")
                            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                            AddVisibleEntry(visibleEntries, item.Name);
                        break;

                    case "IPBanned":
                        foreach (BannedIpEntry item in ReadManagementFile<BannedIpEntry>("banned-ips.json")
                            .Where(x => !string.IsNullOrWhiteSpace(x.Ip))
                            .OrderBy(x => x.Ip, StringComparer.OrdinalIgnoreCase))
                            AddVisibleEntry(visibleEntries, item.Ip);
                        break;
                }
            }
            catch (Exception ex)
            {
                playerManagementEntries[section].Clear();
                MessageBox.Show(
                    "BlockHost couldn't read this server's " + GetManagementFileName(section) +
                    " file.\n\n" + ex.Message,
                    "Could Not Load Player List", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static void AddVisibleEntry(ObservableCollection<string> collection, string value)
        {
            if (!collection.Contains(value, StringComparer.OrdinalIgnoreCase))
                collection.Add(value);
        }

        private async Task<string> GetPlayerUuidForSelectedServerAsync(string username)
        {
            bool onlineMode = bool.TryParse(
                ReadServerProperty("online-mode", "true"), out bool parsedOnlineMode)
                ? parsedOnlineMode : true;

            return onlineMode
                ? await GetMojangUuidAsync(username)
                : GetOfflinePlayerUuid(username);
        }

        private async Task AddPlayerAccountEntryAsync(string username, string section)
        {
            if (!Regex.IsMatch(username, @"^[A-Za-z0-9_]{3,16}$"))
            {
                ShowPlayerManagementMessage(
                    "Enter a valid Minecraft username (3–16 letters, numbers or underscores).", false);
                return;
            }

            string uuid = await GetPlayerUuidForSelectedServerAsync(username);
            string fileName = GetManagementFileName(section);
            string command = "";

            switch (section)
            {
                case "OP":
                    {
                        List<OperatorEntry> entries = ReadManagementFile<OperatorEntry>(fileName);
                        if (entries.Any(x => string.Equals(x.Uuid, uuid, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(x.Name, username, StringComparison.OrdinalIgnoreCase)))
                        {
                            LoadPlayerManagementEntries(section);
                            ShowPlayerManagementMessage("That player is already an operator.", false);
                            return;
                        }

                        int level = int.TryParse(ReadServerProperty("op-permission-level", "4"), out int configured)
                            ? Math.Clamp(configured, 1, 4) : 4;
                        entries.Add(new OperatorEntry
                        {
                            Uuid = uuid,
                            Name = username,
                            Level = level,
                            BypassesPlayerLimit = false
                        });
                        WriteManagementFile(fileName, entries);
                        command = "op " + username;
                        break;
                    }
                case "Whitelist":
                    {
                        List<PlayerListEntry> entries = ReadManagementFile<PlayerListEntry>(fileName);
                        if (entries.Any(x => string.Equals(x.Uuid, uuid, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(x.Name, username, StringComparison.OrdinalIgnoreCase)))
                        {
                            LoadPlayerManagementEntries(section);
                            ShowPlayerManagementMessage("That player is already whitelisted.", false);
                            return;
                        }

                        entries.Add(new PlayerListEntry { Uuid = uuid, Name = username });
                        WriteManagementFile(fileName, entries);
                        command = "whitelist add " + username;
                        break;
                    }
                case "Banned":
                    {
                        List<BannedPlayerEntry> entries = ReadManagementFile<BannedPlayerEntry>(fileName);
                        if (entries.Any(x => string.Equals(x.Uuid, uuid, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(x.Name, username, StringComparison.OrdinalIgnoreCase)))
                        {
                            LoadPlayerManagementEntries(section);
                            ShowPlayerManagementMessage("That player is already banned.", false);
                            return;
                        }

                        entries.Add(new BannedPlayerEntry
                        {
                            Uuid = uuid,
                            Name = username,
                            Created = GetMinecraftBanTimestamp(),
                            Source = "BlockHost",
                            Expires = "forever",
                            Reason = "Banned via BlockHost"
                        });
                        WriteManagementFile(fileName, entries);
                        command = "ban " + username;
                        break;
                    }
            }

            LoadPlayerManagementEntries(section);
            PlayerManagementInput.Clear();
            ShowManagementChangeResult(username + " added", command);
        }

        private void AddIpBanEntry(string ip)
        {
            if (!System.Net.IPAddress.TryParse(ip, out _))
            {
                ShowPlayerManagementMessage("Enter a valid IPv4 or IPv6 address.", false);
                return;
            }

            List<BannedIpEntry> entries = ReadManagementFile<BannedIpEntry>("banned-ips.json");
            if (entries.Any(x => string.Equals(x.Ip, ip, StringComparison.OrdinalIgnoreCase)))
            {
                LoadPlayerManagementEntries("IPBanned");
                ShowPlayerManagementMessage("That IP address is already banned.", false);
                return;
            }

            entries.Add(new BannedIpEntry
            {
                Ip = ip,
                Created = GetMinecraftBanTimestamp(),
                Source = "BlockHost",
                Expires = "forever",
                Reason = "IP banned via BlockHost"
            });
            WriteManagementFile("banned-ips.json", entries);
            LoadPlayerManagementEntries("IPBanned");
            PlayerManagementInput.Clear();
            ShowManagementChangeResult(ip + " banned", "ban-ip " + ip);
        }

        private async Task RemovePlayerAccountEntryAsync(string username, string section)
        {
            string fileName = GetManagementFileName(section);
            string command;
            int removed;

            switch (section)
            {
                case "OP":
                    {
                        List<OperatorEntry> entries = ReadManagementFile<OperatorEntry>(fileName);
                        removed = entries.RemoveAll(x => string.Equals(x.Name, username, StringComparison.OrdinalIgnoreCase));
                        if (removed > 0) WriteManagementFile(fileName, entries);
                        command = "deop " + username;
                        break;
                    }
                case "Whitelist":
                    {
                        List<PlayerListEntry> entries = ReadManagementFile<PlayerListEntry>(fileName);
                        removed = entries.RemoveAll(x => string.Equals(x.Name, username, StringComparison.OrdinalIgnoreCase));
                        if (removed > 0) WriteManagementFile(fileName, entries);
                        command = "whitelist remove " + username;
                        break;
                    }
                case "Banned":
                    {
                        List<BannedPlayerEntry> entries = ReadManagementFile<BannedPlayerEntry>(fileName);
                        removed = entries.RemoveAll(x => string.Equals(x.Name, username, StringComparison.OrdinalIgnoreCase));
                        if (removed > 0) WriteManagementFile(fileName, entries);
                        command = "pardon " + username;
                        break;
                    }
                default:
                    await Task.CompletedTask;
                    return;
            }

            if (removed == 0)
            {
                LoadPlayerManagementEntries(section);
                ShowPlayerManagementMessage("Entry wasn't found in " + fileName + ".", false);
                return;
            }

            LoadPlayerManagementEntries(section);
            ShowManagementChangeResult(username + " removed", command);
            await Task.CompletedTask;
        }

        private void RemoveIpBanEntry(string ip)
        {
            List<BannedIpEntry> entries = ReadManagementFile<BannedIpEntry>("banned-ips.json");
            int removed = entries.RemoveAll(x => string.Equals(x.Ip, ip, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                LoadPlayerManagementEntries("IPBanned");
                ShowPlayerManagementMessage("IP address wasn't found in banned-ips.json.", false);
                return;
            }

            WriteManagementFile("banned-ips.json", entries);
            LoadPlayerManagementEntries("IPBanned");
            ShowManagementChangeResult(ip + " unbanned", "pardon-ip " + ip);
        }

        private void ShowManagementChangeResult(string description, string command)
        {
            if (selectedServer != null && IsServerRunning(selectedServer.FolderPath))
            {
                if (TrySendServerCommand(selectedServer.FolderPath, command))
                    ShowPlayerManagementMessage(description + ". Saved to the server file and sent to the running server.", true);
                else
                    ShowPlayerManagementMessage(description + ". Saved to the JSON file; restart the server if it hasn't applied.", false);
            }
            else
            {
                ShowPlayerManagementMessage(description + ". Saved; it will apply when the server starts.", true);
            }
        }

        private static string GetMinecraftBanTimestamp() =>
            DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " +0000";

        private async Task<string> GetMojangUuidAsync(string username)
        {
            try
            {
                using JsonDocument profile = await GetJsonAsync(
                    "https://api.mojang.com/users/profiles/minecraft/" +
                    Uri.EscapeDataString(username));

                if (!profile.RootElement.TryGetProperty("id", out JsonElement idElement))
                    throw new InvalidOperationException("Mojang did not return a UUID for that username.");

                string id = idElement.GetString() ?? "";
                if (!Regex.IsMatch(id, @"^[0-9a-fA-F]{32}$"))
                    throw new InvalidOperationException("Mojang returned an invalid player UUID.");

                return FormatUuid(id);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    "Mojang did not return a player profile. Check the username and try again.", ex);
            }
        }

        private static string GetOfflinePlayerUuid(string username)
        {
            byte[] hash = System.Security.Cryptography.MD5.HashData(
                Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
            hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
            return FormatUuid(Convert.ToHexString(hash));
        }

        private static string FormatUuid(string hexadecimal)
        {
            string value = hexadecimal.ToLowerInvariant();
            return value[..8] + "-" + value[8..12] + "-" + value[12..16] +
                   "-" + value[16..20] + "-" + value[20..32];
        }

        private bool TrySendServerCommand(string folder, string command)
        {
            if (!runningServerProcesses.TryGetValue(folder, out Process? process) ||
                process.HasExited)
                return false;

            try
            {
                process.StandardInput.WriteLine(command);
                AppendConsoleLine(folder, "> " + command);
                return true;
            }
            catch (Exception ex)
            {
                AppendConsoleLine(folder, "Command failed: " + ex.Message);
                return false;
            }
        }

        private void PlayerManagementInput_TextChanged(
            object sender, TextChangedEventArgs e)
        {
            if (PlayerManagementSuccessText != null)
                PlayerManagementSuccessText.Visibility = Visibility.Collapsed;
        }

        // VERSION SELECTION

        private async void SoftwareBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitialized)
                await LoadVersionsAsync();
        }

        private async Task LoadVersionsAsync()
        {
            if (isLoadingVersions || SoftwareBox.SelectedItem is not ComboBoxItem selectedItem)
                return;

            string software = selectedItem.Content?.ToString() ?? "";
            isLoadingVersions = true;
            VersionBox.ItemsSource = null;
            VersionBox.Items.Clear();
            VersionBox.SelectedIndex = -1;
            VersionBox.IsEnabled = false;
            CreationStatus.Text = "Loading stable Minecraft versions...";
            CreationStatus.Foreground = new SolidColorBrush(Color.FromRgb(170, 184, 197));

            try
            {
                List<string> versions = software switch
                {
                    "Paper" => await GetPaperVersionsAsync(),
                    "Vanilla" => await GetVanillaVersionsAsync(),
                    "Fabric" => await GetFabricVersionsAsync(),
                    "Forge" => await GetForgeVersionsAsync(),
                    "NeoForge" => await GetNeoForgeVersionsAsync(),
                    _ => new List<string>()
                };

                if (versions.Count == 0)
                    throw new Exception("No supported stable versions were found for " + software + ".");

                VersionBox.ItemsSource = versions;
                VersionBox.SelectedIndex = 0;
                VersionBox.IsEnabled = true;
                CreationStatus.Text = $"Loaded {versions.Count} stable versions for {software}.";
                CreationStatus.Foreground = new SolidColorBrush(Color.FromRgb(72, 217, 138));
            }
            catch (Exception ex)
            {
                CreationStatus.Text = "Could not load versions: " + ex.Message;
                CreationStatus.Foreground = new SolidColorBrush(Color.FromRgb(255, 110, 110));
                MessageBox.Show("BlockHost could not retrieve Minecraft versions.\n\n" + ex.Message,
                    "Version Loading Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                isLoadingVersions = false;
            }
        }

        private async Task<List<string>> GetVanillaVersionsAsync()
        {
            using JsonDocument document = await GetJsonAsync(
                "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");

            return document.RootElement.GetProperty("versions")
                .EnumerateArray()
                .Where(v => v.GetProperty("type").GetString() == "release")
                .Select(v => v.GetProperty("id").GetString() ?? "")
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToList();
        }

        private async Task<List<string>> GetPaperVersionsAsync()
        {
            using JsonDocument document = await GetJsonAsync("https://fill.papermc.io/v3/projects/paper");
            HashSet<string> paperVersions = new(StringComparer.OrdinalIgnoreCase);

            foreach (JsonProperty group in document.RootElement.GetProperty("versions").EnumerateObject())
            {
                foreach (JsonElement version in group.Value.EnumerateArray())
                {
                    string? id = version.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                        paperVersions.Add(id);
                }
            }

            return (await GetVanillaVersionsAsync()).Where(paperVersions.Contains).ToList();
        }
        private async Task<string> GetPaperDownloadUrlAsync(string minecraftVersion)
        {
            string url =
                "https://fill.papermc.io/v3/projects/paper/versions/" +
                Uri.EscapeDataString(minecraftVersion) +
                "/builds";

            using JsonDocument document = await GetJsonAsync(url);

            JsonElement builds = document.RootElement;

            if (builds.ValueKind != JsonValueKind.Array)
                throw new Exception("Paper returned an invalid builds response.");

            int latestBuild = -1;
            string? downloadUrl = null;

            foreach (JsonElement build in builds.EnumerateArray())
            {
                if (!build.TryGetProperty("channel", out JsonElement channel) ||
                    channel.GetString() != "STABLE")
                    continue;

                if (!build.TryGetProperty("id", out JsonElement id) ||
                    !id.TryGetInt32(out int buildId))
                    continue;

                if (buildId <= latestBuild)
                    continue;

                if (!build.TryGetProperty("downloads", out JsonElement downloads) ||
                    !downloads.TryGetProperty("server:default", out JsonElement serverDownload) ||
                    !serverDownload.TryGetProperty("url", out JsonElement download))
                    continue;

                string? candidateUrl = download.GetString();

                if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out Uri? downloadUri) ||
                    downloadUri.Scheme != Uri.UriSchemeHttps)
                    continue;

                latestBuild = buildId;
                downloadUrl = candidateUrl;
            }

            if (downloadUrl == null)
                throw new Exception(
                    $"No stable Paper build was found for Minecraft {minecraftVersion}.");

            return downloadUrl;
        }

        private async Task<List<string>> GetFabricVersionsAsync()
        {
            using JsonDocument document = await GetJsonAsync("https://meta.fabricmc.net/v2/versions/game");
            HashSet<string> fabricVersions = new(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement version in document.RootElement.EnumerateArray())
            {
                if (version.GetProperty("stable").GetBoolean())
                {
                    string? id = version.GetProperty("version").GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                        fabricVersions.Add(id);
                }
            }

            return (await GetVanillaVersionsAsync()).Where(fabricVersions.Contains).ToList();
        }

        private async Task<List<string>> GetForgeVersionsAsync()
        {
            using JsonDocument document = await GetJsonAsync(
                "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json");

            HashSet<string> supported = new(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty promotion in document.RootElement.GetProperty("promos").EnumerateObject())
            {
                const string suffix = "-recommended";
                if (promotion.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    supported.Add(promotion.Name[..^suffix.Length]);
            }

            return (await GetVanillaVersionsAsync()).Where(supported.Contains).ToList();
        }

        private async Task<string> GetRecommendedForgeBuildAsync(string minecraftVersion)
        {
            using JsonDocument document = await GetJsonAsync(
                "https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json");

            string key = $"{minecraftVersion}-recommended";

            if (!document.RootElement.GetProperty("promos")
                .TryGetProperty(key, out JsonElement build))
            {
                throw new Exception(
                    $"No recommended Forge build was found for Minecraft {minecraftVersion}.");
            }

            return build.GetString()
                ?? throw new Exception("Forge returned an invalid build number.");
        }



        private async Task<(string LaunchType, string LaunchArguments, string ForgeBuild)>
            InstallForgeAsync(
                string minecraftVersion,
                string stagingFolder,
                int javaMajor,
                IProgress<DownloadProgress> progress)
        {
            string forgeBuild =
                await GetRecommendedForgeBuildAsync(minecraftVersion);

            string forgeVersion =
                $"{minecraftVersion}-{forgeBuild}";

            string installerUrl =
                $"https://maven.minecraftforge.net/net/minecraftforge/forge/" +
                $"{forgeVersion}/forge-{forgeVersion}-installer.jar";

            string installerPath =
                Path.Combine(stagingFolder, "forge-installer.jar");

            string javaExe = GetJavaExecutablePath(javaMajor);

            if (!File.Exists(javaExe))
                throw new Exception($"Java {javaMajor} was not found.");

            InstallationStepText.Text =
                $"Downloading Forge {forgeBuild} installer...";

            await DownloadFileWithProgressAsync(
                installerUrl,
                installerPath,
                progress);

            try
            {
                InstallationStepText.Text =
                    $"Installing Forge {forgeBuild}...";

                ProcessStartInfo startInfo = new()
                {
                    FileName = javaExe,
                    WorkingDirectory = stagingFolder,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                startInfo.ArgumentList.Add("-jar");
                startInfo.ArgumentList.Add(installerPath);
                startInfo.ArgumentList.Add("--installServer");

                using Process process = new()
                {
                    StartInfo = startInfo
                };

                if (!process.Start())
                    throw new Exception("Could not start the Forge installer.");

                Task<string> outputTask =
                    process.StandardOutput.ReadToEndAsync();

                Task<string> errorTask =
                    process.StandardError.ReadToEndAsync();

                await process.WaitForExitAsync();

                string output = await outputTask;
                string error = await errorTask;

                if (process.ExitCode != 0)
                {
                    throw new Exception(
                        $"Forge installer failed with exit code {process.ExitCode}.\n\n" +
                        output + "\n" + error);
                }
            }
            finally
            {
                if (File.Exists(installerPath))
                    File.Delete(installerPath);
            }

            // Modern Forge uses an argument file to launch the server.
            string librariesFolder = Path.Combine(stagingFolder, "libraries");

            string? forgeArgumentsFile = Directory.Exists(librariesFolder)
                ? Directory.GetFiles(
                    librariesFolder,
                    "win_args.txt",
                    SearchOption.AllDirectories).FirstOrDefault()
                : null;

            if (forgeArgumentsFile != null)
            {
                string relativeArgumentsPath =
                    Path.GetRelativePath(stagingFolder, forgeArgumentsFile)
                        .Replace('\\', '/');

                string userJvmArguments =
                    Path.Combine(stagingFolder, "user_jvm_args.txt");

                if (!File.Exists(userJvmArguments))
                    File.WriteAllText(userJvmArguments, "");

                string launchArguments =
                    $"@user_jvm_args.txt @{relativeArgumentsPath}";

                InstallationStepText.Text =
                    $"Forge {forgeBuild} installed successfully.";

                return ("Arguments", launchArguments, forgeBuild);
            }

            // Older Forge versions may provide a dedicated server JAR.
            string? forgeServerJar = Directory
                .GetFiles(
                    stagingFolder,
                    "forge-*-server.jar",
                    SearchOption.AllDirectories)
                .FirstOrDefault();

            if (forgeServerJar != null)
            {
                string relativeJarPath =
                    Path.GetRelativePath(stagingFolder, forgeServerJar);

                string launchArguments =
                    $"-jar \"{relativeJarPath}\"";

                InstallationStepText.Text =
                    $"Forge {forgeBuild} installed successfully.";

                return ("Arguments", launchArguments, forgeBuild);
            }

            throw new Exception(
                "Forge finished installing, but BlockHost couldn't find a supported " +
                "server launch configuration (win_args.txt or a Forge server JAR).\n\n" +
                "The generated files have been preserved for inspection.");
        }


        private async Task<(string LaunchType, string LaunchArguments, string NeoForgeBuild)>
            InstallNeoForgeAsync(
                string minecraftVersion,
                string stagingFolder,
                int javaMajor,
                IProgress<DownloadProgress> progress)
        {
            string neoForgeBuild =
                await GetLatestNeoForgeVersionAsync(minecraftVersion);

            string installerUrl =
                $"https://maven.neoforged.net/releases/net/neoforged/neoforge/" +
                $"{neoForgeBuild}/neoforge-{neoForgeBuild}-installer.jar";

            string installerPath =
                Path.Combine(stagingFolder, "neoforge-installer.jar");

            string javaExe = GetJavaExecutablePath(javaMajor);

            if (!File.Exists(javaExe))
                throw new Exception($"Java {javaMajor} was not found.");

            InstallationStepText.Text =
                $"Downloading NeoForge {neoForgeBuild} installer...";

            await DownloadFileWithProgressAsync(
                installerUrl,
                installerPath,
                progress);

            try
            {
                InstallationStepText.Text =
                    $"Installing NeoForge {neoForgeBuild}...";

                ProcessStartInfo startInfo = new()
                {
                    FileName = javaExe,
                    WorkingDirectory = stagingFolder,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                startInfo.ArgumentList.Add("-jar");
                startInfo.ArgumentList.Add(installerPath);
                startInfo.ArgumentList.Add("--install-server");

                using Process process = new()
                {
                    StartInfo = startInfo
                };

                if (!process.Start())
                    throw new Exception("Could not start the NeoForge installer.");

                Task<string> outputTask =
                    process.StandardOutput.ReadToEndAsync();

                Task<string> errorTask =
                    process.StandardError.ReadToEndAsync();

                await process.WaitForExitAsync();

                string output = await outputTask;
                string error = await errorTask;

                if (process.ExitCode != 0)
                {
                    throw new Exception(
                        $"NeoForge installer failed with exit code {process.ExitCode}.\n\n" +
                        output + "\n" + error);
                }
            }
            finally
            {
                if (File.Exists(installerPath))
                    File.Delete(installerPath);
            }

            // NeoForge uses a generated argument file to launch the server.
            string librariesFolder =
                Path.Combine(stagingFolder, "libraries");

            string? neoForgeArgumentsFile = Directory.Exists(librariesFolder)
                ? Directory.GetFiles(
                    librariesFolder,
                    "win_args.txt",
                    SearchOption.AllDirectories).FirstOrDefault()
                : null;

            if (neoForgeArgumentsFile != null)
            {
                string relativeArgumentsPath =
                    Path.GetRelativePath(stagingFolder, neoForgeArgumentsFile)
                        .Replace('\\', '/');

                string userJvmArguments =
                    Path.Combine(stagingFolder, "user_jvm_args.txt");

                if (!File.Exists(userJvmArguments))
                    File.WriteAllText(userJvmArguments, "");

                string launchArguments =
                    $"@user_jvm_args.txt @{relativeArgumentsPath}";

                InstallationStepText.Text =
                    $"NeoForge {neoForgeBuild} installed successfully.";

                return ("Arguments", launchArguments, neoForgeBuild);
            }

            throw new Exception(
                "NeoForge finished installing, but BlockHost couldn't find its " +
                "server launch configuration (win_args.txt).\n\n" +
                "The generated files have been preserved for inspection.");
        }





        private async Task<List<string>> GetNeoForgeVersionsAsync()
        {
            const string metadataUrl =
                "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml";

            using HttpResponseMessage response =
                await httpClient.GetAsync(metadataUrl);

            response.EnsureSuccessStatusCode();

            string xml = await response.Content.ReadAsStringAsync();

            XDocument document = XDocument.Parse(xml);

            HashSet<string> supported = new(
                StringComparer.OrdinalIgnoreCase);

            foreach (XElement element in document.Descendants()
                .Where(e => e.Name.LocalName == "version"))
            {
                string version = element.Value.Trim();

                if (string.IsNullOrWhiteSpace(version))
                    continue;

                // Older NeoForge versions can include the Minecraft
                // version directly, e.g. 1.20.2-20.2.86.
                if (version.StartsWith("1.", StringComparison.Ordinal))
                {
                    string minecraftVersion = version.Split('-')[0];
                    supported.Add(minecraftVersion);
                    continue;
                }

                // Modern NeoForge versions use build numbers such as
                // 21.1.219, corresponding to Minecraft 1.21.1.
                string[] parts = version.Split('.');

                if (parts.Length >= 2 &&
                    int.TryParse(parts[0], out int major) &&
                    int.TryParse(parts[1], out int minor) &&
                    major >= 20)
                {
                    supported.Add($"1.{major}.{minor}");
                }
            }

            return (await GetVanillaVersionsAsync())
                .Where(supported.Contains)
                .ToList();
        }

        private async Task<string> GetLatestNeoForgeVersionAsync(string minecraftVersion)
        {
            const string metadataUrl =
                "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml";

            using HttpResponseMessage response =
                await httpClient.GetAsync(metadataUrl);

            response.EnsureSuccessStatusCode();

            string xml = await response.Content.ReadAsStringAsync();
            XDocument document = XDocument.Parse(xml);

            List<(string Version, Version Parsed)> compatibleVersions = new();

            foreach (XElement element in document.Descendants()
                .Where(e => e.Name.LocalName == "version"))
            {
                string neoForgeVersion = element.Value.Trim();

                if (string.IsNullOrWhiteSpace(neoForgeVersion))
                    continue;

                string? mappedMinecraftVersion = null;
                string installerVersion = neoForgeVersion;

                // Older format: 1.20.2-20.2.86
                if (neoForgeVersion.StartsWith(
                    minecraftVersion + "-",
                    StringComparison.OrdinalIgnoreCase))
                {
                    string[] parts = neoForgeVersion.Split('-', 2);

                    if (parts.Length != 2)
                        continue;

                    mappedMinecraftVersion = parts[0];
                    installerVersion = parts[1];
                }
                else
                {
                    // Modern format: 21.1.219 -> Minecraft 1.21.1
                    string[] parts = neoForgeVersion.Split('.');

                    if (parts.Length < 3 ||
                        !int.TryParse(parts[0], out int major) ||
                        !int.TryParse(parts[1], out int minor))
                    {
                        continue;
                    }

                    mappedMinecraftVersion = $"1.{major}.{minor}";
                }

                if (!string.Equals(
                    mappedMinecraftVersion,
                    minecraftVersion,
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (Version.TryParse(installerVersion, out Version? parsedVersion))
                {
                    compatibleVersions.Add((installerVersion, parsedVersion));
                }
            }

            var latest = compatibleVersions
                .OrderByDescending(v => v.Parsed)
                .FirstOrDefault();

            if (latest.Version == null)
            {
                throw new Exception(
                    $"No compatible NeoForge release was found for Minecraft {minecraftVersion}.");
            }

            return latest.Version;
        }



        private async Task<JsonDocument> GetJsonAsync(string url)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("BlockHost/0.1");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using HttpResponseMessage response = await httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync();
            return await JsonDocument.ParseAsync(stream);
        }

        // SERVER DISCOVERY

        private sealed class ModrinthProject
        {
            public string ProjectId { get; set; } = "";
            public string Title { get; set; } = "";
            public string AuthorLine { get; set; } = "";
            public string Description { get; set; } = "";
            public string MetadataLine { get; set; } = "";
            public string IconUrl { get; set; } = "";
            public string ProjectUrl { get; set; } = "";
            public bool IsInstalled { get; set; }
        }
        private sealed class ModrinthPlugin
        {
            public string ProjectId { get; set; } = "";
            public string Title { get; set; } = "";
            public string AuthorLine { get; set; } = "";
            public string Description { get; set; } = "";
            public string MetadataLine { get; set; } = "";
            public string IconUrl { get; set; } = "";
            public string ProjectUrl { get; set; } = "";
            public bool IsInstalled { get; set; }
        }

        private sealed class ModVersionEntry
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string VersionNumber { get; set; } = "";
            public string GameVersionsText { get; set; } = "";
            public string LoadersText { get; set; } = "";
            public string DateText { get; set; } = "";
        }

        private sealed class InstalledModRecord
        {
            public string ProjectId { get; set; } = "";
            public string VersionId { get; set; } = "";
            public string Title { get; set; } = "";
            public string MainFile { get; set; } = "";
            public List<string> DependencyFiles { get; set; } = new();
            public List<InstalledDependencyRecord> DependencyMods { get; set; } = new();
        }

        private sealed class InstalledDependencyRecord
        {
            public string ProjectId { get; set; } = "";
            public string VersionId { get; set; } = "";
            public string Title { get; set; } = "";
            public string FileName { get; set; } = "";
        }

        private sealed class InstalledPluginRecord
        {
            public string ProjectId { get; set; } = "";
            public string VersionId { get; set; } = "";
            public string Title { get; set; } = "";
            public string MainFile { get; set; } = "";
            public List<string> DependencyFiles { get; set; } = new();
            public List<InstalledPluginDependencyRecord> DependencyPlugins { get; set; } = new();
        }

        private sealed class InstalledPluginDependencyRecord
        {
            public string ProjectId { get; set; } = "";
            public string VersionId { get; set; } = "";
            public string Title { get; set; } = "";
            public string FileName { get; set; } = "";
        }

        private sealed class ServerEntry
        {
            public string Name { get; set; } = "";
            public string Software { get; set; } = "Unknown";
            public string Version { get; set; } = "Unknown";
            public string FolderPath { get; set; } = "";

            public string LaunchType { get; set; } = "Jar";
            public string LaunchArguments { get; set; } = "";
        }

        private sealed class RecentServerEntry
        {
            public string FolderPath { get; set; } = "";
            public DateTime StartedAtUtc { get; set; }
        }

        private sealed class OperatorEntry
        {
            [JsonPropertyName("uuid")]
            public string Uuid { get; set; } = "";

            [JsonPropertyName("name")]
            public string Name { get; set; } = "";

            [JsonPropertyName("level")]
            public int Level { get; set; } = 4;

            [JsonPropertyName("bypassesPlayerLimit")]
            public bool BypassesPlayerLimit { get; set; }
        }

        private sealed class PlayerListEntry
        {
            [JsonPropertyName("uuid")]
            public string Uuid { get; set; } = "";

            [JsonPropertyName("name")]
            public string Name { get; set; } = "";
        }

        private sealed class BannedPlayerEntry
        {
            [JsonPropertyName("uuid")]
            public string Uuid { get; set; } = "";

            [JsonPropertyName("name")]
            public string Name { get; set; } = "";

            [JsonPropertyName("created")]
            public string Created { get; set; } = "";

            [JsonPropertyName("source")]
            public string Source { get; set; } = "BlockHost";

            [JsonPropertyName("expires")]
            public string Expires { get; set; } = "forever";

            [JsonPropertyName("reason")]
            public string Reason { get; set; } = "Banned via BlockHost";
        }

        private sealed class BannedIpEntry
        {
            [JsonPropertyName("ip")]
            public string Ip { get; set; } = "";

            [JsonPropertyName("created")]
            public string Created { get; set; } = "";

            [JsonPropertyName("source")]
            public string Source { get; set; } = "BlockHost";

            [JsonPropertyName("expires")]
            public string Expires { get; set; } = "forever";

            [JsonPropertyName("reason")]
            public string Reason { get; set; } = "IP banned via BlockHost";
        }

        private readonly List<RecentServerEntry> recentlyStartedServers = new();

        private string RecentServersFile =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "BlockHost",
                "recently-started.json"
            );

        private void LoadServers()
        {
            try
            {
                Directory.CreateDirectory(ServersDirectory);
                List<ServerEntry> servers = new();

                foreach (string folder in Directory.GetDirectories(ServersDirectory))
                {
                    if (Path.GetFileName(folder).Contains(".installing-", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string infoPath = Path.Combine(folder, "server-info.txt");
                    Dictionary<string, string> info = new(StringComparer.OrdinalIgnoreCase);

                    if (File.Exists(infoPath))
                    {
                        foreach (string line in File.ReadAllLines(infoPath))
                        {
                            int separator = line.IndexOf(':');
                            if (separator > 0)
                                info[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                        }
                    }

                    string software = info.GetValueOrDefault("Software", "");
                    string version = info.GetValueOrDefault("Minecraft Version",
                        info.GetValueOrDefault("Version", ""));

                    if (string.IsNullOrWhiteSpace(software))
                        software = DetectSoftware(folder);
                    if (string.IsNullOrWhiteSpace(version))
                        version = DetectVersion(folder);

                    servers.Add(new ServerEntry
                    {
                        Name = info.GetValueOrDefault("Name", Path.GetFileName(folder)),
                        Software = string.IsNullOrWhiteSpace(software) ? "Unknown" : software,
                        Version = string.IsNullOrWhiteSpace(version) ? "Unknown" : version,
                        FolderPath = folder,

                        LaunchType = info.GetValueOrDefault("Launch Type", "Jar"),
                        LaunchArguments = info.GetValueOrDefault("Launch Arguments", "")
                    });
                }

                servers = servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
                ServersList.ItemsSource = servers;
                UpdateRecentlyStartedPanel();
                DashboardTotalServersText.Text = servers.Count.ToString();
                ServerCountText.Text = $"{servers.Count} server{(servers.Count == 1 ? "" : "s")}";
                NoServersPanel.Visibility = servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateDashboardOnlineCount();
            }
            catch (Exception ex)
            {
                ShowError("Could not read the Servers folder: " + ex.Message);
            }
        }

        private void LoadRecentlyStartedServers()
        {
            try
            {
                if (File.Exists(RecentServersFile))
                {
                    List<RecentServerEntry>? saved =
                        JsonSerializer.Deserialize<List<RecentServerEntry>>(
                            File.ReadAllText(RecentServersFile));

                    recentlyStartedServers.Clear();

                    if (saved != null)
                        recentlyStartedServers.AddRange(
                            saved.OrderByDescending(x => x.StartedAtUtc).Take(3));
                }
            }
            catch (Exception ex)
            {
                recentlyStartedServers.Clear();
                Debug.WriteLine("Could not load recent servers: " + ex.Message);
            }

            UpdateRecentlyStartedPanel();
        }

        private void SaveRecentlyStartedServers()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecentServersFile)!);

                File.WriteAllText(
                    RecentServersFile,
                    JsonSerializer.Serialize(recentlyStartedServers,
                        new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Could not save recent servers: " + ex.Message);
            }
        }

        private void RecordRecentlyStartedServer(string folder)
        {
            recentlyStartedServers.RemoveAll(x =>
                x.FolderPath.Equals(folder, StringComparison.OrdinalIgnoreCase));

            recentlyStartedServers.Insert(0, new RecentServerEntry
            {
                FolderPath = folder,
                StartedAtUtc = DateTime.UtcNow
            });

            if (recentlyStartedServers.Count > 3)
                recentlyStartedServers.RemoveRange(3, recentlyStartedServers.Count - 3);

            SaveRecentlyStartedServers();
            UpdateRecentlyStartedPanel();
        }

        private void UpdateRecentlyStartedPanel()
        {
            RecentlyStartedList.Children.Clear();

            List<ServerEntry> servers =
                (ServersList.ItemsSource as IEnumerable<ServerEntry>)?.ToList()
                ?? new List<ServerEntry>();

            bool removedMissingServers = false;

            foreach (RecentServerEntry recent in recentlyStartedServers.ToList())
            {
                ServerEntry? server = servers.FirstOrDefault(x =>
                    x.FolderPath.Equals(recent.FolderPath,
                        StringComparison.OrdinalIgnoreCase));

                if (server == null)
                {
                    recentlyStartedServers.Remove(recent);
                    removedMissingServers = true;
                    continue;
                }

                Border row = new()
                {
                    Background = new SolidColorBrush(Color.FromRgb(22, 31, 41)),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 0, 9)
                };

                Grid layout = new();

                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                StackPanel details = new()
                {
                    VerticalAlignment = VerticalAlignment.Center
                };

                details.Children.Add(new TextBlock
                {
                    Text = server.Name,
                    Foreground = Brushes.White,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold
                });

                details.Children.Add(new TextBlock
                {
                    Text = $"{server.Software} • Minecraft {server.Version}",
                    Foreground = new SolidColorBrush(Color.FromRgb(135, 151, 166)),
                    FontSize = 11,
                    Margin = new Thickness(0, 3, 0, 0)
                });

                Grid.SetColumn(details, 0);
                layout.Children.Add(details);

                bool isRunning = IsServerRunning(server.FolderPath);

                Button startButton = new()
                {
                    Content = isRunning ? "Stop" : "Start",
                    Tag = server,
                    Width = 75,
                    Height = 32,
                    Margin = new Thickness(8, 0, 0, 0),
                    Background = isRunning
                        ? Brushes.Firebrick
                        : Brushes.ForestGreen,
                    Foreground = Brushes.White,
                    BorderBrush = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    FontWeight = FontWeights.SemiBold,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    IsEnabled = true
                };

                Button manageButton = new()
                {
                    Content = "Manage",
                    Tag = server,
                    Width = 80,
                    Height = 32,
                    Margin = new Thickness(8, 0, 0, 0),
                    Background = new SolidColorBrush(Color.FromRgb(39, 105, 166)),
                    Foreground = Brushes.White,
                    BorderThickness = new Thickness(0),
                    FontWeight = FontWeights.SemiBold,
                    Cursor = System.Windows.Input.Cursors.Hand
                };

                startButton.Click += async (_, _) =>
                {
                    ManageServer_Click(manageButton, new RoutedEventArgs());

                    if (IsServerRunning(server.FolderPath))
                    {
                        await StopServerAsync(server.FolderPath);
                    }
                    else
                    {
                        await StartServerAsync(server);
                    }

                    RefreshServerControls();
                    UpdateRecentlyStartedPanel();
                };

                manageButton.Click += ManageServer_Click;

                Grid.SetColumn(startButton, 1);
                Grid.SetColumn(manageButton, 2);

                layout.Children.Add(startButton);
                layout.Children.Add(manageButton);

                row.Child = layout;
                RecentlyStartedList.Children.Add(row);
            }

            RecentlyStartedPanel.Visibility =
                RecentlyStartedList.Children.Count > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            if (removedMissingServers)
                SaveRecentlyStartedServers();
        }

        private static string DetectSoftware(string folder)
        {
            string[] files = Directory.GetFiles(folder).Select(Path.GetFileName).Where(x => x != null).Cast<string>().ToArray();
            if (files.Any(f => f.StartsWith("paper", StringComparison.OrdinalIgnoreCase))) return "Paper";
            if (files.Any(f => f.StartsWith("fabric", StringComparison.OrdinalIgnoreCase))) return "Fabric";
            if (files.Any(f => f.StartsWith("forge", StringComparison.OrdinalIgnoreCase))) return "Forge";
            if (files.Any(f => f.Equals("server.jar", StringComparison.OrdinalIgnoreCase))) return "Vanilla";
            return "Unknown";
        }

        private static string DetectVersion(string folder)
        {
            string? jar = Directory.GetFiles(folder, "*.jar")
                .Select(Path.GetFileName)
                .FirstOrDefault(name => name != null &&
                    (name.StartsWith("paper-", StringComparison.OrdinalIgnoreCase) ||
                     name.StartsWith("forge-", StringComparison.OrdinalIgnoreCase)));
            return jar ?? "Unknown";
        }

        private void RefreshServers_Click(object sender, RoutedEventArgs e) => LoadServers();

        // SERVER MANAGEMENT WORKSPACE

        private void ManageServer_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not ServerEntry server)
                return;

            selectedServer = server;
            ManageServerTitle.Text = server.Name;
            ManageNameStat.Text = server.Name;
            ManageSoftwareStat.Text = server.Software;
            ManageVersionStat.Text = selectedServer.Version;
            ManagePlayersStat.Text = "—";

            // Show the Mods tab for mod-loader servers. NeoForge is included now
            // so the tab will appear automatically when NeoForge support is added.
            bool usesMods = server.Software.Equals("Fabric", StringComparison.OrdinalIgnoreCase) ||
                            server.Software.Equals("Forge", StringComparison.OrdinalIgnoreCase) ||
                            server.Software.Equals("NeoForge", StringComparison.OrdinalIgnoreCase);
            bool usesPlugins = server.Software.Equals("Paper", StringComparison.OrdinalIgnoreCase);

            if (usesMods)
            {
                ModsPluginsTabButton.Content = "Mods";
                ModsPluginsTabButton.Tag = "Mods";
                ModsPluginsTabButton.Visibility = Visibility.Visible;
            }
            else if (usesPlugins)
            {
                ModsPluginsTabButton.Content = "Plugins";
                ModsPluginsTabButton.Tag = "Plugins";
                ModsPluginsTabButton.Visibility = Visibility.Visible;
            }
            else
            {
                ModsPluginsTabButton.Visibility = Visibility.Collapsed;
            }

            currentFilesDirectory = server.FolderPath;
            LoadConsoleHistory();
            RefreshServerControls();
            ShowManageTab("Server");

            DashboardContent.Visibility = Visibility.Collapsed;
            MyServersContent.Visibility = Visibility.Collapsed;
            ManageServerContent.Visibility = Visibility.Visible;

            SetActiveNavigation("My Servers");
        }

        private void BackToServers_Click(object sender, RoutedEventArgs e)
        {
            ManageServerContent.Visibility = Visibility.Collapsed;
            MyServersContent.Visibility = Visibility.Visible;
            selectedServer = null;
            currentFilesDirectory = null;
            LoadServers();
        }

        private void ManageTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string tab)
                ShowManageTab(tab);
        }


        private void ShowManageTab(string tab)
        {
            if (tab == "Mods" && (selectedServer == null ||
                (!selectedServer.Software.Equals("Fabric", StringComparison.OrdinalIgnoreCase) &&
                 !selectedServer.Software.Equals("Forge", StringComparison.OrdinalIgnoreCase) &&
                 !selectedServer.Software.Equals("NeoForge", StringComparison.OrdinalIgnoreCase))))
                return;

            if (tab == "Plugins" && (selectedServer == null ||
                !selectedServer.Software.Equals("Paper", StringComparison.OrdinalIgnoreCase)))
                return;

            // Hide every tab first.
            ServerTabContent.Visibility = Visibility.Collapsed;
            ManageTabContent.Visibility = Visibility.Collapsed;
            PlayersTabContent.Visibility = Visibility.Collapsed;
            WorldTabContent.Visibility = Visibility.Collapsed;
            FilesTabContent.Visibility = Visibility.Collapsed;
            ModsTabContent.Visibility = Visibility.Collapsed;
            PluginsTabContent.Visibility = Visibility.Collapsed;

            // Give World, Mods and Plugins more vertical room.
            bool compactTab = tab == "World" || tab == "Mods" || tab == "Plugins";

            ManageServerStatsBorder.Visibility = compactTab
                ? Visibility.Collapsed
                : Visibility.Visible;

            ManageServerContent.RowDefinitions[1].Height = compactTab
                ? new GridLength(0)
                : GridLength.Auto;

            // Show the selected tab.
            switch (tab)
            {
                case "Server":
                    ServerTabContent.Visibility = Visibility.Visible;
                    break;

                case "Options":
                    ManageTabContent.Visibility = Visibility.Visible;
                    LoadServerOptions();
                    break;

                case "Players":
                    PlayersTabContent.Visibility = Visibility.Visible;
                    break;

                case "World":
                    WorldTabContent.Visibility = Visibility.Visible;
                    RefreshWorldInfo();
                    return;

                case "Mods":
                    ModsTabContent.Visibility = Visibility.Visible;
                    ModsCompatibilityText.Text =
                        $"{selectedServer?.Software} • Minecraft {selectedServer?.Version}";

                    if (modrinthProjects.Count == 0)
                        _ = SearchModrinthModsAsync();
                    break;

                case "Plugins":
                    PluginsTabContent.Visibility = Visibility.Visible;
                    PluginsCompatibilityText.Text =
                        $"Paper • Minecraft {selectedServer?.Version}";

                    if (modrinthPlugins.Count == 0)
                        _ = SearchModrinthPluginsAsync();
                    break;

                case "Files":
                    FilesTabContent.Visibility = Visibility.Visible;

                    if (selectedServer != null)
                    {
                        currentFilesDirectory ??= selectedServer.FolderPath;
                        LoadFiles();
                    }
                    return;

                default:
                    ManageTabContent.Visibility = Visibility.Visible;
                    break;
            }

            ManageTabTitle.Text = tab;

            ManageTabDescription.Text = tab switch
            {
                "Options" => "Configure difficulty, gamemode, online mode and whitelist settings.",
                "Players" => "Manage operators, banned players and the whitelist.",
                "Mods" => "Browse and manage mods for this server.",
                "Plugins" => "Browse and manage plugins for this Paper server.",
                "World" => "Generate a seed, upload a world or download your current world.",
                _ => "Start, stop, restart and view your server console."
            };
        }


        // ==========================================
        // MODRINTH MOD BROWSER
        // ==========================================

        private async void SearchModsButton_Click(object sender, RoutedEventArgs e)
        {
            await SearchModrinthModsAsync();
        }

        private void ModsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            modSearchDebounceTimer.Stop();
            modSearchDebounceTimer.Start();
        }

        private void ModsSortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || selectedServer == null)
                return;

            modSearchDebounceTimer.Stop();
            modSearchDebounceTimer.Start();
        }

        private async void ModSearchDebounceTimer_Tick(object? sender, EventArgs e)
        {
            modSearchDebounceTimer.Stop();
            await SearchModrinthModsAsync();
        }
        private async void PluginSearchDebounceTimer_Tick(object? sender, EventArgs e)
        {
            pluginSearchDebounceTimer.Stop();
            await SearchModrinthPluginsAsync();
        }

        private void PluginsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            pluginSearchDebounceTimer.Stop();
            pluginSearchDebounceTimer.Start();
        }

        private void PluginsSortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || selectedServer == null)
                return;

            pluginSearchDebounceTimer.Stop();
            pluginSearchDebounceTimer.Start();
        }

        private async void SearchPluginsButton_Click(object sender, RoutedEventArgs e)
        {
            await SearchModrinthPluginsAsync();
        }


        private async Task SearchModrinthModsAsync()
        {
            if (selectedServer == null)
                return;

            if (isSearchingMods)
            {
                modSearchPending = true;
                return;
            }

            modSearchPending = false;

            string loader = selectedServer.Software.ToLowerInvariant() switch
            {
                "fabric" => "fabric",
                "forge" => "forge",
                "neoforge" => "neoforge",
                _ => ""
            };

            if (string.IsNullOrEmpty(loader))
            {
                ModsResultsStatus.Text = "This server software does not support mods.";
                return;
            }

            isSearchingMods = true;
            ModsResultsStatus.Text = "Searching Modrinth...";
            modrinthProjects.Clear();

            try
            {
                string query = ModsSearchBox.Text?.Trim() ?? "";
                string sort = (ModsSortCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "relevance";

                // Restrict results to mods compatible with this Minecraft version and loader.
                // The environment facet excludes client-only and single-player-only projects.
                string[][] facets =
                [
                    ["project_type:mod"],
                    [$"categories:{loader}"],
                    [$"versions:{selectedServer.Version}"],
                    [
                        "environment:client_and_server",
                        "environment:server_only",
                        "environment:server_only_client_optional",
                        "environment:dedicated_server_only",
                        "environment:client_or_server",
                        "environment:client_or_server_prefers_both"
                    ]
                ];

                string facetsJson = Uri.EscapeDataString(JsonSerializer.Serialize(facets));
                string queryPart = Uri.EscapeDataString(query);
                string url = $"https://api.modrinth.com/v2/search?query={queryPart}&facets={facetsJson}&limit=50&index={Uri.EscapeDataString(sort)}";

                using HttpRequestMessage request = new(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("BlockHost/2.0");
                using HttpResponseMessage response = await httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();

                await using Stream stream = await response.Content.ReadAsStreamAsync();
                using JsonDocument document = await JsonDocument.ParseAsync(stream);

                if (document.RootElement.TryGetProperty("hits", out JsonElement hits) &&
                    hits.ValueKind == JsonValueKind.Array)
                {
                    List<InstalledModRecord> savedRecords = GetInstalledModRecords();
                    List<ModrinthProject> searchResults = new();

                    foreach (JsonElement hit in hits.EnumerateArray())
                    {
                        string title = GetJsonString(hit, "title");
                        string projectId = GetJsonString(hit, "project_id");
                        if (string.IsNullOrWhiteSpace(projectId))
                            continue;

                        string author = GetJsonString(hit, "author");
                        string description = GetJsonString(hit, "description");
                        string icon = GetJsonString(hit, "icon_url");
                        string slug = GetJsonString(hit, "slug");
                        string downloads = hit.TryGetProperty("downloads", out JsonElement count) &&
                            long.TryParse(count.ToString(), out long downloadCount)
                            ? downloadCount.ToString("N0", CultureInfo.InvariantCulture) : "0";

                        searchResults.Add(new ModrinthProject
                        {
                            ProjectId = projectId,
                            Title = title,
                            AuthorLine = $"By {author} • Modrinth",
                            Description = description,
                            MetadataLine = $"{downloads} downloads • {loader} • Minecraft {selectedServer.Version}",
                            IconUrl = icon,
                            ProjectUrl = $"https://modrinth.com/mod/{(string.IsNullOrWhiteSpace(slug) ? projectId : slug)}",
                            IsInstalled = savedRecords.Any(m =>
                                string.Equals(m.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                        });
                    }

                    // Project IDs are not reliably embedded in mod JARs. For mods that were
                    // installed before BlockHost's registry existed, compare the actual JAR
                    // filenames against the files published by each Modrinth project.
                    string modsDirectory = Path.Combine(selectedServer.FolderPath, "mods");
                    using SemaphoreSlim lookupLimit = new(6);
                    Task[] detectionTasks = searchResults.Select(async project =>
                    {
                        if (project.IsInstalled || !Directory.Exists(modsDirectory))
                            return;

                        await lookupLimit.WaitAsync();
                        try
                        {
                            project.IsInstalled = await IsModrinthProjectInstalledAsync(
                                project.ProjectId, modsDirectory, loader, selectedServer.Version);
                        }
                        catch
                        {
                            // If Modrinth's lookup is unavailable, preserve the registry result.
                        }
                        finally
                        {
                            lookupLimit.Release();
                        }
                    }).ToArray();

                    await Task.WhenAll(detectionTasks);
                    foreach (ModrinthProject project in searchResults)
                        modrinthProjects.Add(project);
                }

                ModsResultsStatus.Text = modrinthProjects.Count == 0
                    ? "No compatible mods found. Try a different search."
                    : $"Showing {modrinthProjects.Count} compatible results from Modrinth.";
            }
            catch (Exception ex)
            {
                ModsResultsStatus.Text = $"Modrinth search failed: {ex.Message}";
            }
            finally
            {
                isSearchingMods = false;
                if (modSearchPending)
                {
                    modSearchPending = false;
                    _ = Dispatcher.BeginInvoke(new Action(async () => await SearchModrinthModsAsync()));
                }
            }
        }


        private async Task SearchModrinthPluginsAsync()
        {
            if (selectedServer == null)
                return;

            if (!selectedServer.Software.Equals("Paper", StringComparison.OrdinalIgnoreCase))
                return;

            if (isSearchingPlugins)
            {
                pluginSearchPending = true;
                return;
            }

            pluginSearchPending = false;
            isSearchingPlugins = true;

            PluginsResultsStatus.Text = "Searching Modrinth...";
            modrinthPlugins.Clear();

            try
            {
                string query = PluginsSearchBox.Text?.Trim() ?? "";
                string sort = (PluginsSortCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString()
                    ?? "relevance";

                // Restrict results to Paper plugins compatible with this Minecraft version.
                string[][] facets =
                [
                    ["project_type:plugin"],
            ["categories:paper"],
            [$"versions:{selectedServer.Version}"]
                ];

                string facetsJson = Uri.EscapeDataString(JsonSerializer.Serialize(facets));
                string queryPart = Uri.EscapeDataString(query);

                string url =
                    $"https://api.modrinth.com/v2/search?query={queryPart}&facets={facetsJson}&limit=50&index={Uri.EscapeDataString(sort)}";

                using HttpRequestMessage request = new(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("BlockHost/2.0");

                using HttpResponseMessage response = await httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();

                await using Stream stream = await response.Content.ReadAsStreamAsync();
                using JsonDocument document = await JsonDocument.ParseAsync(stream);

                if (document.RootElement.TryGetProperty("hits", out JsonElement hits) &&
                    hits.ValueKind == JsonValueKind.Array)
                {
                    List<InstalledPluginRecord> savedRecords = GetInstalledPluginRecords();
                    List<ModrinthPlugin> searchResults = new();

                    foreach (JsonElement hit in hits.EnumerateArray())
                    {
                        string projectId = GetJsonString(hit, "project_id");

                        if (string.IsNullOrWhiteSpace(projectId))
                            continue;

                        string title = GetJsonString(hit, "title");
                        string author = GetJsonString(hit, "author");
                        string description = GetJsonString(hit, "description");
                        string icon = GetJsonString(hit, "icon_url");
                        string slug = GetJsonString(hit, "slug");

                        string downloads =
                            hit.TryGetProperty("downloads", out JsonElement count) &&
                            long.TryParse(count.ToString(), out long downloadCount)
                                ? downloadCount.ToString("N0", CultureInfo.InvariantCulture)
                                : "0";

                        searchResults.Add(new ModrinthPlugin
                        {
                            ProjectId = projectId,
                            Title = title,
                            AuthorLine = $"By {author} • Modrinth",
                            Description = description,
                            MetadataLine = $"{downloads} downloads • Paper • Minecraft {selectedServer.Version}",
                            IconUrl = icon,
                            ProjectUrl = $"https://modrinth.com/plugin/{(string.IsNullOrWhiteSpace(slug) ? projectId : slug)}",
                            IsInstalled = savedRecords.Any(p =>
                                string.Equals(
                                    p.ProjectId,
                                    projectId,
                                    StringComparison.OrdinalIgnoreCase))
                        });
                    }

                    // Detect plugins installed before BlockHost's plugin registry existed.
                    string pluginsDirectory = Path.Combine(selectedServer.FolderPath, "plugins");

                    using SemaphoreSlim lookupLimit = new(6);

                    Task[] detectionTasks = searchResults.Select(async plugin =>
                    {
                        if (plugin.IsInstalled || !Directory.Exists(pluginsDirectory))
                            return;

                        await lookupLimit.WaitAsync();

                        try
                        {
                            plugin.IsInstalled = await IsModrinthPluginInstalledAsync(
    plugin.ProjectId,
    pluginsDirectory,
    "paper",
    selectedServer.Version);
                        }
                        catch
                        {
                            // Preserve the registry result if Modrinth's lookup fails.
                        }
                        finally
                        {
                            lookupLimit.Release();
                        }
                    }).ToArray();

                    await Task.WhenAll(detectionTasks);

                    foreach (ModrinthPlugin plugin in searchResults)
                        modrinthPlugins.Add(plugin);
                }

                PluginsResultsStatus.Text = modrinthPlugins.Count == 0
                    ? "No compatible plugins found. Try a different search."
                    : $"Showing {modrinthPlugins.Count} compatible results from Modrinth.";
            }
            catch (Exception ex)
            {
                PluginsResultsStatus.Text = $"Modrinth plugin search failed: {ex.Message}";
            }
            finally
            {
                isSearchingPlugins = false;

                if (pluginSearchPending)
                {
                    pluginSearchPending = false;

                    _ = Dispatcher.BeginInvoke(
                        new Action(async () => await SearchModrinthPluginsAsync()));
                }
            }
        }


        private static string GetJsonString(JsonElement element, string propertyName)
        {
            return element.TryGetProperty(propertyName, out JsonElement value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
        }

        private async Task<bool> IsModrinthProjectInstalledAsync(
            string projectId, string modsDirectory, string loader, string minecraftVersion)
        {
            if (!Directory.Exists(modsDirectory))
                return false;

            string url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version" +
                $"?loaders={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader }))}" +
                $"&game_versions={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { minecraftVersion }))}";

            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("BlockHost/2.0");
            using HttpResponseMessage response = await httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync();
            using JsonDocument versions = await JsonDocument.ParseAsync(stream);

            HashSet<string> installedFileNames = Directory
    .EnumerateFiles(modsDirectory, "*.jar")
    .Select(Path.GetFileName)
    .OfType<string>()
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement version in versions.RootElement.EnumerateArray())
            {
                if (!version.TryGetProperty("files", out JsonElement files) ||
                    files.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (JsonElement file in files.EnumerateArray())
                {
                    string fileName = GetJsonString(file, "filename");
                    if (!string.IsNullOrWhiteSpace(fileName) && installedFileNames.Contains(fileName))
                    {
                        // Migrate mods installed before BlockHost's registry existed,
                        // so the Remove action has a concrete JAR filename to delete.
                        lock (installedModsRegistryLock)
                        {
                            List<InstalledModRecord> records = GetInstalledModRecords();
                            InstalledModRecord? existing = records.FirstOrDefault(r =>
                                string.Equals(r.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));
                            if (existing == null)
                            {
                                records.Add(new InstalledModRecord
                                {
                                    ProjectId = projectId,
                                    VersionId = GetJsonString(version, "id"),
                                    Title = projectId,
                                    MainFile = fileName
                                });
                            }
                            else
                            {
                                // Repair incomplete/old registry entries using the exact
                                // filename returned by Modrinth's version metadata.
                                existing.MainFile = fileName;
                                existing.VersionId = GetJsonString(version, "id");
                                if (string.IsNullOrWhiteSpace(existing.Title) || existing.Title == projectId)
                                    existing.Title = projectId;
                            }
                            SaveInstalledModRecords(records);
                        }
                        return true;
                    }
                }
            }

            return false;
        }


        private async Task<bool> IsModrinthPluginInstalledAsync(
            string projectId, string pluginsDirectory, string loader, string minecraftVersion)
        {
            if (!Directory.Exists(pluginsDirectory))
                return false;

            string url = $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version" +
                $"?loaders={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader }))}" +
                $"&game_versions={Uri.EscapeDataString(JsonSerializer.Serialize(new[] { minecraftVersion }))}";

            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("BlockHost/2.0");

            using HttpResponseMessage response = await httpClient.SendAsync(request);
            response.EnsureSuccessStatusCode();

            await using Stream stream = await response.Content.ReadAsStreamAsync();
            using JsonDocument versions = await JsonDocument.ParseAsync(stream);

            HashSet<string> installedFileNames = Directory
    .EnumerateFiles(pluginsDirectory, "*.jar")
    .Select(Path.GetFileName)
    .OfType<string>()
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (JsonElement version in versions.RootElement.EnumerateArray())
            {
                if (!version.TryGetProperty("files", out JsonElement files) ||
                    files.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (JsonElement file in files.EnumerateArray())
                {
                    string fileName = GetJsonString(file, "filename");

                    if (string.IsNullOrWhiteSpace(fileName) ||
                        !installedFileNames.Contains(fileName))
                        continue;

                    lock (installedModsRegistryLock)
                    {
                        List<InstalledPluginRecord> records = GetInstalledPluginRecords();

                        InstalledPluginRecord? existing = records.FirstOrDefault(r =>
                            string.Equals(r.ProjectId, projectId, StringComparison.OrdinalIgnoreCase));

                        if (existing == null)
                        {
                            records.Add(new InstalledPluginRecord
                            {
                                ProjectId = projectId,
                                VersionId = GetJsonString(version, "id"),
                                Title = projectId,
                                MainFile = fileName
                            });
                        }
                        else
                        {
                            existing.MainFile = fileName;
                            existing.VersionId = GetJsonString(version, "id");

                            if (string.IsNullOrWhiteSpace(existing.Title) ||
                                existing.Title == projectId)
                            {
                                existing.Title = projectId;
                            }
                        }

                        SaveInstalledPluginRecords(records);
                    }

                    return true;
                }
            }

            return false;
        }




        private async void InstallMod_Click(object sender, RoutedEventArgs e)
        {
            if (e is RoutedEventArgs routedArgs) routedArgs.Handled = true;
            if (sender is not Button installButton ||
                installButton.Tag is not string projectId ||
                selectedServer == null)
                return;

            if (IsServerRunning(selectedServer.FolderPath))
            {
                MessageBox.Show(
                    "Stop the Minecraft server before installing mods.",
                    "Server Is Running",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string loader = selectedServer.Software.ToLowerInvariant() switch
            {
                "fabric" => "fabric",
                "forge" => "forge",
                "neoforge" => "neoforge",
                _ => ""
            };

            if (string.IsNullOrWhiteSpace(loader))
            {
                MessageBox.Show(
                    "This server software is not supported by the mod installer.",
                    "Unsupported Server",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            ModrinthProject? project =
                modrinthProjects.FirstOrDefault(p => p.ProjectId == projectId);

            if (project == null)
                return;

            if (project.IsInstalled)
            {
                RemoveMod(project);
                return;
            }

            installButton.IsEnabled = false;

            try
            {
                string modsDirectory = Path.Combine(
                    selectedServer.FolderPath, "mods");

                ModrinthModInstaller installer = new();

                ModrinthInstallResult result = await installer.InstallAsync(
                    projectId,
                    project.Title,
                    selectedServer.Version,
                    loader,
                    modsDirectory,

                    message =>
                    {
                        ModsResultsStatus.Text = message;
                        return Task.CompletedTask;
                    },

                    fileName =>
                    {
                        MessageBoxResult answer = MessageBox.Show(
                            $"A different file named '{fileName}' already exists.\n\n" +
                            "Replace it? BlockHost will keep a backup.",
                            "Mod Already Installed",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);

                        return Task.FromResult(answer == MessageBoxResult.Yes);
                    });

                if (File.Exists(Path.Combine(modsDirectory, result.MainFileName)))
                {
                    // Track the requested mod even when its JAR was already present.
                    // Shared dependency JARs are deliberately not registered for removal.
                    string mainFile = result.MainFileName;
                    List<InstalledModRecord> records = GetInstalledModRecords();
                    records.RemoveAll(m => string.Equals(m.ProjectId, projectId,
                        StringComparison.OrdinalIgnoreCase));
                    records.Add(new InstalledModRecord
                    {
                        ProjectId = projectId,
                        VersionId = result.MainVersionId,
                        Title = project.Title,
                        MainFile = mainFile,
                        DependencyFiles = result.DependencyFiles,
                        DependencyMods = result.DependencyMods.Select(d => new InstalledDependencyRecord
                        {
                            ProjectId = d.ProjectId,
                            VersionId = d.VersionId,
                            Title = d.Title,
                            FileName = d.FileName
                        }).ToList()
                    });
                    SaveInstalledModRecords(records);
                    project.IsInstalled = true;
                    ModsResultsList.Items.Refresh();
                }

                ModsResultsStatus.Text =
                    $"{project.Title} installed. Updating BlockSync manifest...";

                try
                {
                    BlockSyncManifest manifest =
                        await BlockSyncManifestService.GenerateAsync(
                            selectedServer.FolderPath,
                            selectedServer.Name,
                            selectedServer.Software,
                            selectedServer.Version);

                    ModsResultsStatus.Text =
                        $"{project.Title} installed • {result.InstalledFiles.Count} files added " +
                        $"• Manifest updated • {manifest.Mods.Count} mods";
                }
                catch (Exception manifestException)
                {
                    ModsResultsStatus.Text =
                        $"{project.Title} installed, but manifest update failed: " +
                        manifestException.Message;
                }

                MessageBox.Show(
                    $"{project.Title} installation completed!\n\n" +
                    $"Required dependencies resolved: {result.DependencyCount}\n" +
                    $"New files installed: {result.InstalledFiles.Count}\n" +
                    $"Files already present: {result.AlreadyPresentFiles.Count}\n\n" +
                    $"Location:\n{modsDirectory}",
                    "BlockHost — Mod Installation",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (OperationCanceledException ex)
            {
                ModsResultsStatus.Text = ex.Message;
            }
            catch (Exception ex)
            {
                ModsResultsStatus.Text =
                    $"Could not install {project.Title}: {ex.Message}";

                MessageBox.Show(
                    $"Could not install {project.Title}:\n\n{ex.Message}",
                    "Mod Installation Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                installButton.IsEnabled = true;
            }
        }



        private static readonly object installedModsRegistryLock = new();

        private string InstalledModsRecordPath => selectedServer == null
            ? string.Empty : Path.Combine(selectedServer.FolderPath, ".blockhost-installed-mods.json");
        private string InstalledPluginsRecordPath => selectedServer == null
    ? string.Empty : Path.Combine(selectedServer.FolderPath, ".blockhost-installed-plugins.json");

        private List<InstalledModRecord> GetInstalledModRecords()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(InstalledModsRecordPath) || !File.Exists(InstalledModsRecordPath))
                    return new List<InstalledModRecord>();
                return JsonSerializer.Deserialize<List<InstalledModRecord>>(
                    File.ReadAllText(InstalledModsRecordPath)) ?? new List<InstalledModRecord>();
            }
            catch { return new List<InstalledModRecord>(); }
        }

        private void SaveInstalledModRecords(List<InstalledModRecord> records)
        {
            if (!string.IsNullOrWhiteSpace(InstalledModsRecordPath))
                File.WriteAllText(InstalledModsRecordPath,
                    JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
        }

        private List<InstalledPluginRecord> GetInstalledPluginRecords()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(InstalledPluginsRecordPath) ||
                    !File.Exists(InstalledPluginsRecordPath))
                    return new List<InstalledPluginRecord>();

                return JsonSerializer.Deserialize<List<InstalledPluginRecord>>(
                    File.ReadAllText(InstalledPluginsRecordPath))
                    ?? new List<InstalledPluginRecord>();
            }
            catch
            {
                return new List<InstalledPluginRecord>();
            }
        }

        private void SaveInstalledPluginRecords(List<InstalledPluginRecord> records)
        {
            if (!string.IsNullOrWhiteSpace(InstalledPluginsRecordPath))
            {
                File.WriteAllText(
                    InstalledPluginsRecordPath,
                    JsonSerializer.Serialize(records,
                        new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        private void RemoveMod(ModrinthProject project)
        {
            if (selectedServer == null) return;
            if (IsServerRunning(selectedServer.FolderPath))
            {
                MessageBox.Show("Stop the Minecraft server before removing mods.",
                    "Server Is Running", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string modsDirectory = Path.Combine(selectedServer.FolderPath, "mods");
            List<InstalledModRecord> records = GetInstalledModRecords();
            InstalledModRecord? record = records.FirstOrDefault(m =>
                string.Equals(m.ProjectId, project.ProjectId, StringComparison.OrdinalIgnoreCase));

            // The search-time Modrinth filename match should have migrated this entry.
            // Never guess a JAR by searching for the Project ID: Modrinth IDs are not
            // generally embedded in filenames.
            if (record == null || string.IsNullOrWhiteSpace(record.MainFile))
            {
                MessageBox.Show(
                    "BlockHost has not matched this mod to an exact JAR filename yet. " +
                    "Refresh the mod search while online, then try again.",
                    "Mod File Not Identified", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!File.Exists(Path.Combine(modsDirectory, record.MainFile)))
            {
                MessageBox.Show(
                    $"The registered mod file could not be found:\n{record.MainFile}\n\n" +
                    "Refresh the mod list to update its installation status.",
                    "Mod File Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            List<string> dependencies = (record.DependencyFiles ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool removeDependencies = false;
            if (dependencies.Count > 0)
            {
                string dependencyList = string.Join("\n", dependencies.Select(f =>
                    "• " + Path.GetFileNameWithoutExtension(f) + " (" + f + ")"));
                MessageBoxResult answer = MessageBox.Show(
                    $"'{project.Title}' requires these dependencies:\n\n{dependencyList}\n\n" +
                    "Do you also want to uninstall these dependencies?\n\n" +
                    "Yes = remove the mod and dependencies that are not needed by another tracked mod.\n" +
                    "No = remove only this mod.",
                    "Remove Mod Dependencies?", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (answer == MessageBoxResult.Cancel) return;
                removeDependencies = answer == MessageBoxResult.Yes;
            }

            List<string> filesToDelete = new() { record.MainFile };
            if (removeDependencies)
            {
                foreach (string dependencyFile in dependencies)
                {
                    bool neededByAnotherMod = records.Any(other =>
                        !ReferenceEquals(other, record) &&
                        (string.Equals(other.MainFile, dependencyFile, StringComparison.OrdinalIgnoreCase) ||
                         (other.DependencyFiles ?? new List<string>()).Any(f =>
                             string.Equals(f, dependencyFile, StringComparison.OrdinalIgnoreCase))));
                    if (!neededByAnotherMod)
                        filesToDelete.Add(dependencyFile);
                }
            }

            foreach (string file in filesToDelete.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string fullPath = Path.Combine(modsDirectory, file);
                if (File.Exists(fullPath)) File.Delete(fullPath);
            }

            records.Remove(record);
            // Remove registry entries for dependency projects only when their actual
            // main JAR was deleted. Keep entries for shared dependencies that remain.
            HashSet<string> deletedFiles = filesToDelete.ToHashSet(StringComparer.OrdinalIgnoreCase);
            records.RemoveAll(r => !string.IsNullOrWhiteSpace(r.MainFile) && deletedFiles.Contains(r.MainFile));
            SaveInstalledModRecords(records);

            project.IsInstalled = false;
            foreach (ModrinthProject visibleProject in modrinthProjects)
            {
                if (records.Any(r => string.Equals(r.ProjectId, visibleProject.ProjectId, StringComparison.OrdinalIgnoreCase)))
                    visibleProject.IsInstalled = true;
            }
            ModsResultsList.Items.Refresh();
            ModsResultsStatus.Text = removeDependencies
                ? $"{project.Title} removed. Unused dependencies removed; shared dependencies were kept."
                : $"{project.Title} removed. Dependencies were kept.";

            _ = Task.Run(async () =>
            {
                try
                {
                    await BlockSyncManifestService.GenerateAsync(selectedServer.FolderPath,
                        selectedServer.Name, selectedServer.Software, selectedServer.Version);
                }
                catch (Exception ex)
                {
                    await Dispatcher.InvokeAsync(() => ModsResultsStatus.Text =
                        $"{project.Title} removed, but manifest update failed: {ex.Message}");
                }
            });
        }

        private async void ModCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not ModrinthProject project)
                return;
            await ShowModDetailsAsync(project);
            e.Handled = true;
        }
        private async void PluginCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement element ||
                element.DataContext is not ModrinthPlugin plugin)
                return;

            await ShowPluginDetailsAsync(plugin);
            e.Handled = true;
        }



        private async void PluginCardInstallRemove_Click(
            object sender, RoutedEventArgs e)
        {
            if (sender is not Button button ||
                button.DataContext is not ModrinthPlugin plugin)
            {
                return;
            }

            e.Handled = true;

            if (selectedServer == null ||
                !selectedServer.Software.Equals(
                    "Paper", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (plugin.IsInstalled)
            {
                await RemoveInstalledPluginAsync(
                    plugin.ProjectId,
                    button,
                    message => PluginsResultsStatus.Text = message);

                return;
            }

            button.IsEnabled = false;

            try
            {
                string minecraftVersion = selectedServer.Version;

                PluginsResultsStatus.Text =
                    $"Finding a compatible version of {plugin.Title}...";

                string versionId =
                    await GetLatestCompatiblePluginVersionIdAsync(
                        plugin.ProjectId,
                        minecraftVersion);

                await InstallPluginVersionAsync(
                    plugin,
                    versionId,
                    button,
                    message => PluginsResultsStatus.Text = message);
            }
            catch (Exception ex)
            {
                PluginsResultsStatus.Text =
                    $"Installation failed: {ex.Message}";
            }
            finally
            {
                button.IsEnabled = true;
            }
        }




        private async Task ShowModDetailsAsync(ModrinthProject project)
        {
            ModsResultsPanel.Visibility = Visibility.Collapsed;
            ModDetailsPanel.Visibility = Visibility.Visible;
            ModDetailsTitle.Text = project.Title;
            ModDetailsAuthor.Text = project.AuthorLine;
            ModDetailsDescription.Text = "Loading project description...";
            ModDetailsVersions.Children.Clear();
            ModDetailsStatus.Text = "Loading versions...";

            try
            {
                using JsonDocument projectDoc = await GetJsonAsync(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(project.ProjectId)}");
                JsonElement root = projectDoc.RootElement;
                string body = GetJsonString(root, "body");
                ModDetailsDescription.Text = string.IsNullOrWhiteSpace(body) ? project.Description : body;

                string loader = selectedServer?.Software.ToLowerInvariant() switch
                {
                    "fabric" => "fabric", "forge" => "forge", "neoforge" => "neoforge", _ => ""
                };
                string loadersJson = Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader }));
                string gamesJson = Uri.EscapeDataString(JsonSerializer.Serialize(new[] { selectedServer?.Version ?? "" }));
                using JsonDocument versionsDoc = await GetJsonAsync(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(project.ProjectId)}/version?loaders={loadersJson}&game_versions={gamesJson}");

                foreach (JsonElement version in versionsDoc.RootElement.EnumerateArray())
                {
                    string versionId = GetJsonString(version, "id");
                    string versionName = GetJsonString(version, "name");
                    string versionNumber = GetJsonString(version, "version_number");
                    string gameVersions = version.TryGetProperty("game_versions", out JsonElement games) && games.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", games.EnumerateArray().Select(v => v.GetString())) : "";
                    string loaders = version.TryGetProperty("loaders", out JsonElement loaderArray) && loaderArray.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", loaderArray.EnumerateArray().Select(v => v.GetString())) : "";
                    string date = GetJsonString(version, "date_published");
                    if (string.IsNullOrWhiteSpace(versionId)) continue;

                    Border card = new() { Background = new SolidColorBrush(Color.FromRgb(25, 35, 45)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 71)), BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(7), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 7) };
                    Grid row = new();
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    StackPanel info = new();
                    info.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(versionName) ? versionNumber : versionName,
                        Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 13 });
                    info.Children.Add(new TextBlock { Text = $"{versionNumber} • Minecraft {gameVersions} • {loaders}",
                        Foreground = new SolidColorBrush(Color.FromRgb(145, 160, 174)), FontSize = 11, Margin = new Thickness(0, 4, 8, 0) });
                    Grid.SetColumn(info, 0); row.Children.Add(info);
                    Button install = new() { Content = "Install this version", Tag = (project.ProjectId, versionId),
                        Padding = new Thickness(12, 7, 12, 7), Background = new SolidColorBrush(Color.FromRgb(22, 139, 75)),
                        Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = Cursors.Hand };
                    install.Click += InstallSpecificModVersion_Click;
                    Grid.SetColumn(install, 1); row.Children.Add(install);
                    card.Child = row;
                    ModDetailsVersions.Children.Add(card);
                }
                ModDetailsStatus.Text = $"{ModDetailsVersions.Children.Count} compatible versions";
            }
            catch (Exception ex)
            {
                ModDetailsStatus.Text = "Could not load mod details: " + ex.Message;
                ModDetailsDescription.Text = project.Description;
            }
        }



        private async Task ShowPluginDetailsAsync(ModrinthPlugin plugin)
        {
            if (selectedServer == null ||
                !selectedServer.Software.Equals(
                    "Paper", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            PluginsResultsPanel.Visibility = Visibility.Collapsed;
            PluginDetailsPanel.Visibility = Visibility.Visible;

            PluginDetailsTitle.Text = plugin.Title;
            PluginDetailsAuthor.Text = plugin.AuthorLine;
            PluginDetailsDescription.Text = "Loading project description...";
            PluginDetailsVersions.Children.Clear();
            PluginDetailsStatus.Text = "Loading versions...";

            // Check the installed-plugin registry.
            List<InstalledPluginRecord> records = GetInstalledPluginRecords();

            plugin.IsInstalled = records.Any(record =>
                record.ProjectId.Equals(
                    plugin.ProjectId,
                    StringComparison.OrdinalIgnoreCase));

            PluginInstallRemoveButton.Tag = plugin.ProjectId;
            PluginInstallRemoveButton.Content = "Remove plugin";
            PluginInstallRemoveButton.Visibility = plugin.IsInstalled
                ? Visibility.Visible
                : Visibility.Collapsed;

            try
            {
                using JsonDocument projectDoc = await GetJsonAsync(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(plugin.ProjectId)}");

                JsonElement root = projectDoc.RootElement;
                string body = GetJsonString(root, "body");

                PluginDetailsDescription.Text =
                    string.IsNullOrWhiteSpace(body) ? plugin.Description : body;

                string loadersJson = Uri.EscapeDataString(
                    JsonSerializer.Serialize(new[] { "paper" }));

                string gamesJson = Uri.EscapeDataString(
                    JsonSerializer.Serialize(new[] { selectedServer.Version }));

                using JsonDocument versionsDoc = await GetJsonAsync(
                    $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(plugin.ProjectId)}/version?loaders={loadersJson}&game_versions={gamesJson}");

                foreach (JsonElement version in versionsDoc.RootElement.EnumerateArray())
                {
                    string versionId = GetJsonString(version, "id");
                    string versionName = GetJsonString(version, "name");
                    string versionNumber = GetJsonString(version, "version_number");

                    string gameVersions =
                        version.TryGetProperty("game_versions", out JsonElement games) &&
                        games.ValueKind == JsonValueKind.Array
                            ? string.Join(", ", games.EnumerateArray().Select(v => v.GetString()))
                            : "";

                    string loaders =
                        version.TryGetProperty("loaders", out JsonElement loaderArray) &&
                        loaderArray.ValueKind == JsonValueKind.Array
                            ? string.Join(", ", loaderArray.EnumerateArray().Select(v => v.GetString()))
                            : "";

                    if (string.IsNullOrWhiteSpace(versionId))
                        continue;

                    Border card = new()
                    {
                        Background = new SolidColorBrush(Color.FromRgb(25, 35, 45)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(42, 57, 71)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(7),
                        Padding = new Thickness(10),
                        Margin = new Thickness(0, 0, 0, 7)
                    };

                    Grid row = new();
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition
                    {
                        Width = GridLength.Auto
                    });

                    StackPanel info = new();

                    info.Children.Add(new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(versionName)
                            ? versionNumber
                            : versionName,
                        Foreground = Brushes.White,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 13
                    });

                    info.Children.Add(new TextBlock
                    {
                        Text = $"{versionNumber} • Minecraft {gameVersions} • {loaders}",
                        Foreground = new SolidColorBrush(Color.FromRgb(145, 160, 174)),
                        FontSize = 11,
                        Margin = new Thickness(0, 4, 8, 0)
                    });

                    Grid.SetColumn(info, 0);
                    row.Children.Add(info);

                    Button install = new()
                    {
                        Content = "Install this version",
                        Tag = (plugin.ProjectId, versionId),
                        Padding = new Thickness(12, 7, 12, 7),
                        Background = new SolidColorBrush(Color.FromRgb(22, 139, 75)),
                        Foreground = Brushes.White,
                        BorderThickness = new Thickness(0),
                        Cursor = Cursors.Hand
                    };

                    install.Click += InstallSpecificPluginVersion_Click;

                    Grid.SetColumn(install, 1);
                    row.Children.Add(install);

                    card.Child = row;
                    PluginDetailsVersions.Children.Add(card);
                }

                PluginDetailsStatus.Text =
                    $"{PluginDetailsVersions.Children.Count} compatible versions" +
                    (plugin.IsInstalled ? " • Installed" : "");
            }
            catch (Exception ex)
            {
                PluginDetailsStatus.Text =
                    "Could not load plugin details: " + ex.Message;

                PluginDetailsDescription.Text = plugin.Description;
            }
        }

        private async Task<string> GetLatestCompatiblePluginVersionIdAsync(
            string projectId,
            string minecraftVersion)
        {
            string loadersJson = Uri.EscapeDataString(
                JsonSerializer.Serialize(new[] { "paper" }));

            string gamesJson = Uri.EscapeDataString(
                JsonSerializer.Serialize(new[] { minecraftVersion }));

            using JsonDocument versionsDoc = await GetJsonAsync(
                $"https://api.modrinth.com/v2/project/{Uri.EscapeDataString(projectId)}/version?loaders={loadersJson}&game_versions={gamesJson}");

            foreach (JsonElement version in versionsDoc.RootElement.EnumerateArray())
            {
                string versionId = GetJsonString(version, "id");

                if (!string.IsNullOrWhiteSpace(versionId))
                    return versionId;
            }

            throw new InvalidOperationException(
                $"No compatible Paper version was found for Minecraft {minecraftVersion}.");
        }



        private async void InstallSpecificModVersion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not ValueTuple<string, string> selection || selectedServer == null)
                return;
            ModrinthProject? project = modrinthProjects.FirstOrDefault(p => p.ProjectId == selection.Item1);
            if (project == null) return;
            // Reuse the normal installer pipeline, passing the selected Modrinth version ID.
            if (IsServerRunning(selectedServer.FolderPath))
            {
                MessageBox.Show("Stop the server before installing mods.", "Server Is Running",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            button.IsEnabled = false;
            try
            {
                string loader = selectedServer.Software.ToLowerInvariant();
                ModrinthModInstaller installer = new();
                ModrinthInstallResult result = await installer.InstallAsync(selection.Item1, project.Title,
                    selectedServer.Version, loader, Path.Combine(selectedServer.FolderPath, "mods"),
                    message => { ModsResultsStatus.Text = message; return Task.CompletedTask; },
                    fileName => Task.FromResult(MessageBox.Show(
                        $"A file named '{fileName}' already exists. Replace it?", "Mod Already Installed",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes), selection.Item2);
                if (File.Exists(Path.Combine(selectedServer.FolderPath, "mods", result.MainFileName)))
                {
                    List<InstalledModRecord> records = GetInstalledModRecords();
                    records.RemoveAll(m => string.Equals(m.ProjectId, selection.Item1, StringComparison.OrdinalIgnoreCase));
                    records.Add(new InstalledModRecord
                    {
                        ProjectId = selection.Item1,
                        VersionId = result.MainVersionId,
                        Title = project.Title,
                        MainFile = result.MainFileName,
                        DependencyFiles = result.DependencyFiles,
                        DependencyMods = result.DependencyMods.Select(d => new InstalledDependencyRecord
                        {
                            ProjectId = d.ProjectId,
                            VersionId = d.VersionId,
                            Title = d.Title,
                            FileName = d.FileName
                        }).ToList()
                    });
                    SaveInstalledModRecords(records);
                    project.IsInstalled = true;
                    ModsResultsList.Items.Refresh();

                    try
                    {
                        BlockSyncManifest manifest = await BlockSyncManifestService.GenerateAsync(
                            selectedServer.FolderPath,
                            selectedServer.Name,
                            selectedServer.Software,
                            selectedServer.Version);
                        ModDetailsStatus.Text = $"{project.Title} installed • Manifest updated • {manifest.Mods.Count} mods";
                    }
                    catch (Exception manifestException)
                    {
                        ModDetailsStatus.Text = $"{project.Title} installed, but manifest update failed: {manifestException.Message}";
                    }
                }
                else
                {
                    ModDetailsStatus.Text = $"{project.Title} installed, but its main JAR could not be found.";
                }
            }
            catch (Exception ex) { ModDetailsStatus.Text = "Installation failed: " + ex.Message; }
            finally { button.IsEnabled = true; }
        }



        private async void InstallSpecificPluginVersion_Click(
            object sender, RoutedEventArgs e)
        {
            if (selectedServer == null ||
                !selectedServer.Software.Equals(
                    "Paper", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (sender is not Button button ||
                button.Tag is not ValueTuple<string, string> selection)
            {
                return;
            }

            string projectId = selection.Item1;
            string versionId = selection.Item2;

            ModrinthPlugin? plugin = modrinthPlugins.FirstOrDefault(
                p => p.ProjectId == projectId);

            if (plugin == null)
                return;

            await InstallPluginVersionAsync(
                plugin,
                versionId,
                button,
                message => PluginDetailsStatus.Text = message);
        }

        private async Task InstallPluginVersionAsync(
            ModrinthPlugin plugin,
            string versionId,
            Button? button,
            Action<string> reportStatus)
        {
            if (selectedServer == null ||
                !selectedServer.Software.Equals(
                    "Paper", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var server = selectedServer;

            if (button != null)
                button.IsEnabled = false;

            reportStatus("Installing plugin...");

            try
            {
                string pluginsDirectory = Path.Combine(
                    server.FolderPath, "plugins");

                var installer = new ModrinthPluginInstaller();

                ModrinthPluginInstallResult result = await installer.InstallAsync(
                    plugin.ProjectId,
                    plugin.Title,
                    server.Version,
                    pluginsDirectory,
                    versionId,
                    message => Dispatcher.Invoke(() => reportStatus(message)),
                    message =>
                    {
                        MessageBoxResult answer = MessageBox.Show(
                            message,
                            "Replace existing plugin?",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);

                        return Task.FromResult(
                            answer == MessageBoxResult.Yes);
                    });

                List<InstalledPluginRecord> records =
                    GetInstalledPluginRecords();

                records.RemoveAll(record =>
                    record.ProjectId.Equals(
                        result.MainProjectId,
                        StringComparison.OrdinalIgnoreCase));

                records.Add(new InstalledPluginRecord
                {
                    ProjectId = result.MainProjectId,
                    VersionId = result.MainVersionId,
                    Title = plugin.Title,
                    MainFile = result.MainFileName,
                    DependencyFiles = result.DependencyPlugins
                        .Select(dependency => dependency.FileName)
                        .ToList(),
                    DependencyPlugins = result.DependencyPlugins
                        .Select(dependency => new InstalledPluginDependencyRecord
                        {
                            ProjectId = dependency.ProjectId,
                            VersionId = dependency.VersionId,
                            Title = dependency.Title,
                            FileName = dependency.FileName
                        })
                        .ToList()
                });

                SaveInstalledPluginRecords(records);

                plugin.IsInstalled = true;

                PluginsResultsList.Items.Refresh();

                reportStatus($"Successfully installed {plugin.Title}!");
            }
            catch (OperationCanceledException)
            {
                reportStatus("Installation cancelled.");
            }
            catch (Exception ex)
            {
                reportStatus($"Installation failed: {ex.Message}");
            }
            finally
            {
                if (button != null)
                    button.IsEnabled = true;
            }
        }



        private async void InstallPlugin_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button ||
                button.Tag is not string projectId)
            {
                return;
            }

            await RemoveInstalledPluginAsync(
                projectId,
                button,
                message => PluginDetailsStatus.Text = message);
        }

        private async Task RemoveInstalledPluginAsync(
            string projectId,
            Button? button,
            Action<string> reportStatus)
        {
            if (selectedServer == null ||
                !selectedServer.Software.Equals(
                    "Paper", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var server = selectedServer;

            List<InstalledPluginRecord> records = GetInstalledPluginRecords();

            InstalledPluginRecord? record = records.FirstOrDefault(r =>
                r.ProjectId.Equals(
                    projectId, StringComparison.OrdinalIgnoreCase));

            if (record == null)
            {
                reportStatus("Plugin installation record not found.");
                return;
            }

            MessageBoxResult answer = MessageBox.Show(
                $"Are you sure you want to remove {record.Title}?",
                "Remove plugin",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer != MessageBoxResult.Yes)
                return;

            if (button != null)
                button.IsEnabled = false;

            reportStatus("Removing plugin...");

            try
            {
                string pluginsDirectory = Path.Combine(
                    server.FolderPath, "plugins");

                var filesToDelete = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(record.MainFile))
                    filesToDelete.Add(record.MainFile);

                foreach (string dependencyFile in record.DependencyFiles)
                {
                    bool usedByAnotherPlugin = records
                        .Where(r => !r.ProjectId.Equals(
                            record.ProjectId,
                            StringComparison.OrdinalIgnoreCase))
                        .Any(r =>
                            r.DependencyFiles.Contains(
                                dependencyFile,
                                StringComparer.OrdinalIgnoreCase) ||
                            r.MainFile.Equals(
                                dependencyFile,
                                StringComparison.OrdinalIgnoreCase));

                    if (!usedByAnotherPlugin)
                        filesToDelete.Add(dependencyFile);
                }

                foreach (string fileName in filesToDelete)
                {
                    if (string.IsNullOrWhiteSpace(fileName) ||
                        Path.GetFileName(fileName) != fileName)
                    {
                        continue;
                    }

                    string filePath = Path.Combine(
                        pluginsDirectory, fileName);

                    if (File.Exists(filePath))
                        File.Delete(filePath);
                }

                records.RemoveAll(r =>
                    r.ProjectId.Equals(
                        projectId,
                        StringComparison.OrdinalIgnoreCase));

                SaveInstalledPluginRecords(records);

                ModrinthPlugin? plugin = modrinthPlugins.FirstOrDefault(p =>
                    p.ProjectId.Equals(
                        projectId,
                        StringComparison.OrdinalIgnoreCase));

                if (plugin != null)
                    plugin.IsInstalled = false;

                PluginsResultsList.Items.Refresh();

                PluginInstallRemoveButton.Visibility = Visibility.Collapsed;

                reportStatus($"Successfully removed {record.Title}.");
            }
            catch (Exception ex)
            {
                reportStatus("Could not remove plugin: " + ex.Message);
            }
            finally
            {
                if (button != null)
                    button.IsEnabled = true;
            }
        }




        private void BackToModsResults_Click(object sender, RoutedEventArgs e)
        {
            ModDetailsPanel.Visibility = Visibility.Collapsed;
            ModsResultsPanel.Visibility = Visibility.Visible;
        }

        private void BackToPluginsResults_Click(object sender, RoutedEventArgs e)
        {
            PluginDetailsPanel.Visibility = Visibility.Collapsed;
            PluginsResultsPanel.Visibility = Visibility.Visible;
        }

        // ==========================================
        // WORLD MANAGEMENT
        // ==========================================

        private string GetCurrentWorldName()
        {
            string name = ReadServerProperty("level-name", "world").Trim();
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".." ||
                !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
                return "world";
            return name;
        }

        private string GetCurrentWorldPath()
        {
            if (selectedServer == null)
                throw new InvalidOperationException("No server is selected.");
            return Path.Combine(selectedServer.FolderPath, GetCurrentWorldName());
        }

        private static string FormatWorldBytes(long bytes)
        {
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return $"{value:0.##} {units[unit]}";
        }

        private static (long Size, DateTime Modified) GetDirectoryStats(string path)
        {
            long size = 0;
            DateTime modified = Directory.GetLastWriteTime(path);
            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    FileInfo info = new(file);
                    size += info.Length;
                    if (info.LastWriteTime > modified)
                        modified = info.LastWriteTime;
                }
                catch { }
            }
            return (size, modified);
        }

        private void RefreshWorldInfo()
        {
            if (selectedServer == null)
                return;

            try
            {
                string worldName = GetCurrentWorldName();
                string worldPath = GetCurrentWorldPath();
                WorldNameText.Text = worldName;
                WorldPathText.Text = worldPath;

                bool running = IsServerRunning(selectedServer.FolderPath);
                WorldStatusText.Text = running ? "Server running" : "Server stopped";
                WorldStatusText.Foreground = new SolidColorBrush(running
                    ? Color.FromRgb(255, 190, 90) : Color.FromRgb(72, 217, 138));

                if (!Directory.Exists(worldPath))
                {
                    WorldSizeText.Text = "Not generated";
                    WorldModifiedText.Text = "—";
                    return;
                }

                var stats = GetDirectoryStats(worldPath);
                WorldSizeText.Text = FormatWorldBytes(stats.Size);
                WorldModifiedText.Text = stats.Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            }
            catch (Exception ex)
            {
                WorldActionStatusText.Text = "Could not read world information: " + ex.Message;
            }
        }

        private void RefreshWorld_Click(object sender, RoutedEventArgs e)
        {
            WorldActionStatusText.Text = "";
            RefreshWorldInfo();
        }

        private bool EnsureWorldServerStopped(string action)
        {
            if (selectedServer == null)
                return false;
            if (!IsServerRunning(selectedServer.FolderPath))
                return true;

            MessageBox.Show($"Stop the server before you {action}. This protects your world from corruption.",
                "Stop Server First", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        private string CreateWorldBackup(string worldPath)
        {
            if (selectedServer == null)
                throw new InvalidOperationException("No server is selected.");
            if (!Directory.Exists(worldPath))
                return "";

            string backupRoot = Path.Combine(selectedServer.FolderPath, ".blockhost-world-backups");
            Directory.CreateDirectory(backupRoot);
            string backupName = Path.GetFileName(worldPath) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string backupPath = Path.Combine(backupRoot, backupName);
            int suffix = 1;
            while (Directory.Exists(backupPath))
                backupPath = Path.Combine(backupRoot, backupName + "_" + suffix++);

            Directory.Move(worldPath, backupPath);
            return backupPath;
        }

        private void DownloadWorld_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null || !EnsureWorldServerStopped("download the world"))
                return;

            string worldPath = GetCurrentWorldPath();
            if (!Directory.Exists(worldPath) || !File.Exists(Path.Combine(worldPath, "level.dat")))
            {
                MessageBox.Show("The current world folder does not contain level.dat. Start the server once to generate a world, or upload a valid world first.",
                    "World Not Found", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SaveFileDialog dialog = new()
            {
                Title = "Download Minecraft World",
                FileName = GetCurrentWorldName() + ".zip",
                DefaultExt = ".zip",
                Filter = "ZIP archive (*.zip)|*.zip"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                WorldActionStatusText.Text = "Creating world archive...";
                ZipFile.CreateFromDirectory(worldPath, dialog.FileName, CompressionLevel.Fastest, false);
                WorldActionStatusText.Text = "World downloaded successfully: " + dialog.FileName;
                MessageBox.Show("Your world has been downloaded successfully.",
                    "World Downloaded", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                WorldActionStatusText.Text = "World download failed: " + ex.Message;
                MessageBox.Show("Could not download the world:\n\n" + ex.Message,
                    "Download Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                RefreshWorldInfo();
            }
        }

        private static string ExtractWorldArchive(string archivePath, string destination)
        {
            Directory.CreateDirectory(destination);
            string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;

            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(relative))
                    throw new InvalidDataException("The ZIP contains an invalid absolute path.");

                string target = Path.GetFullPath(Path.Combine(destination, relative));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                    !target.Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The ZIP contains a path that escapes the extraction folder.");

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }

            if (File.Exists(Path.Combine(destination, "level.dat")))
                return destination;

            string[] candidates = Directory.GetDirectories(destination)
                .Where(dir => File.Exists(Path.Combine(dir, "level.dat"))).ToArray();
            if (candidates.Length == 1)
                return candidates[0];

            throw new InvalidDataException("The ZIP must contain a Minecraft world with level.dat at its root, or inside one top-level folder.");
        }

        private void UploadWorld_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null || !EnsureWorldServerStopped("upload a world"))
                return;

            OpenFileDialog dialog = new()
            {
                Title = "Choose a Minecraft World ZIP",
                Filter = "ZIP archive (*.zip)|*.zip",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true)
                return;

            string? staging = null;
            string? backupPath = null;
            string worldPath = GetCurrentWorldPath();
            try
            {
                WorldActionStatusText.Text = "Importing world archive...";
                staging = Path.Combine(selectedServer.FolderPath,
                    ".blockhost-world-import-" + Guid.NewGuid().ToString("N"));
                string importedWorld = ExtractWorldArchive(dialog.FileName, staging);

                backupPath = CreateWorldBackup(worldPath);
                Directory.CreateDirectory(Path.GetDirectoryName(worldPath)!);
                if (Directory.Exists(worldPath))
                    throw new IOException("The destination world folder already exists and could not be moved aside.");

                if (Path.GetFullPath(importedWorld).Equals(Path.GetFullPath(staging), StringComparison.OrdinalIgnoreCase))
                {
                    Directory.Move(staging, worldPath);
                    staging = null;
                }
                else
                {
                    Directory.Move(importedWorld, worldPath);
                }

                WorldActionStatusText.Text = !string.IsNullOrEmpty(backupPath)
                    ? "World uploaded. Previous world backup: " + backupPath
                    : "World uploaded successfully.";
                MessageBox.Show("The world was uploaded successfully. Start your server to load it.",
                    "World Uploaded", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(backupPath) && Directory.Exists(backupPath) && !Directory.Exists(worldPath))
                {
                    try { Directory.Move(backupPath, worldPath); } catch { }
                }
                WorldActionStatusText.Text = "World upload failed: " + ex.Message;
                MessageBox.Show("Could not upload the world:\n\n" + ex.Message,
                    "Upload Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(staging) && Directory.Exists(staging))
                {
                    try { Directory.Delete(staging, true); } catch { }
                }
                RefreshWorldInfo();
            }
        }

        private void GenerateWorld_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null || !EnsureWorldServerStopped("generate a new world"))
                return;

            string seed = WorldSeedBox.Text.Trim();
            string worldType = (WorldTypeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "minecraft:normal";
            bool structures = WorldStructuresCheck.IsChecked == true;
            string worldPath = GetCurrentWorldPath();

            MessageBoxResult confirm = MessageBox.Show(
                "Generate a new world with these settings?\n\n" +
                "Your current world will be moved into BlockHost's world-backups folder first.\n\n" +
                "The new world will be created the next time you start the server.",
                "Generate New World", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
                return;

            string backupPath = "";
            try
            {
                backupPath = CreateWorldBackup(worldPath);
                UpdateServerProperties(new Dictionary<string, string>
                {
                    ["level-seed"] = seed,
                    ["level-type"] = worldType,
                    ["generate-structures"] = structures ? "true" : "false"
                });

                WorldActionStatusText.Text = !string.IsNullOrEmpty(backupPath)
                    ? "New world settings saved. Previous world backup: " + backupPath
                    : "New world settings saved.";
                MessageBox.Show("World settings saved! Start the server to generate the new world.",
                    "Ready to Generate", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrWhiteSpace(backupPath) && Directory.Exists(backupPath) && !Directory.Exists(worldPath))
                {
                    try { Directory.Move(backupPath, worldPath); } catch { }
                }
                WorldActionStatusText.Text = "Could not prepare the new world: " + ex.Message;
                MessageBox.Show("Could not prepare the new world:\n\n" + ex.Message,
                    "World Generation Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                RefreshWorldInfo();
            }
        }

        // ==========================================
        // PLAYER MANAGEMENT SECTION NAVIGATION
        // ==========================================

        private void ShowPlayerManagementList(string type)
        {
            if (selectedServer == null)
                return;

            string section;
            string title;
            string description;

            switch (type)
            {
                case "whitelist":
                    section = "Whitelist";
                    title = "Whitelist";
                    description = "Manage players allowed to join your server.";
                    break;

                case "ops":
                    section = "OP";
                    title = "OP Players";
                    description = "Manage players with server operator permissions.";
                    break;

                case "banned-players":
                    section = "Banned";
                    title = "Banned Players";
                    description = "Manage Minecraft accounts banned from your server.";
                    break;

                case "banned-ips":
                    section = "IPBanned";
                    title = "IP Banned Players";
                    description = "Manage IP addresses banned from your server.";
                    break;

                default:
                    return;
            }

            currentPlayerManagementSection = section;

            PlayerManagementTitle.Text = title;
            PlayerManagementDescription.Text = description;

            PlayerManagementInput.Clear();
            PlayerManagementSuccessText.Visibility = Visibility.Collapsed;

            // Every management card loads from its corresponding Minecraft JSON file.
            LoadPlayerManagementEntries(section);

            PlayerManagementList.ItemsSource = playerManagementEntries[section];

            // Switch from the four-card overview to the dedicated category view.
            PlayerManagementOverview.Visibility = Visibility.Collapsed;
            PlayerManagementPanel.Visibility = Visibility.Visible;
        }

        private void BackToPlayerCategoriesButton_Click(
            object sender, RoutedEventArgs e)
        {
            currentPlayerManagementSection = null;

            PlayerManagementInput.Clear();
            PlayerManagementSuccessText.Visibility = Visibility.Collapsed;
            PlayerManagementPanel.Visibility = Visibility.Collapsed;
            PlayerManagementOverview.Visibility = Visibility.Visible;
        }

        // ==========================================
        // SERVER OPTIONS
        // ==========================================

        private string ServerPropertiesPath =>
            Path.Combine(selectedServer!.FolderPath, "server.properties");

        private string ReadServerProperty(string key, string defaultValue)
        {
            if (selectedServer == null)
                return defaultValue;

            string path = ServerPropertiesPath;

            if (!File.Exists(path))
                return defaultValue;

            foreach (string line in File.ReadAllLines(path))
            {
                string trimmed = line.Trim();

                if (trimmed.StartsWith("#"))
                    continue;

                int separator = trimmed.IndexOf('=');

                if (separator < 0)
                    continue;

                string currentKey = trimmed[..separator].Trim();

                if (currentKey.Equals(key, StringComparison.OrdinalIgnoreCase))
                    return trimmed[(separator + 1)..].Trim();
            }

            return defaultValue;
        }

        private void SelectComboValue(ComboBox comboBox, string value)
        {
            foreach (var item in comboBox.Items)
            {
                if (item is ComboBoxItem comboItem)
                {
                    if (string.Equals(
                        comboItem.Content?.ToString(),
                        value,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        comboBox.SelectedItem = item;
                        return;
                    }
                }
                else if (string.Equals(
                    item?.ToString(),
                    value,
                    StringComparison.OrdinalIgnoreCase))
                {
                    comboBox.SelectedItem = item;
                    return;
                }
            }

            if (comboBox.Items.Count > 0)
                comboBox.SelectedIndex = 0;
        }

        private string GetComboValue(ComboBox comboBox)
        {
            if (comboBox.SelectedItem is ComboBoxItem item)
                return item.Content?.ToString()?.ToLowerInvariant() ?? "";

            return comboBox.SelectedItem?.ToString()?.ToLowerInvariant() ?? "";
        }


        private void LoadServerOptions()
        {
            if (selectedServer == null)
                return;

            pendingServerIconPath = null;
            removeServerIconRequested = false;

            OptionsServerNameBox.Text = selectedServer.Name;

            OptionsMotdBox.Text =
                ReadServerProperty("motd", "A Minecraft Server");

            SelectComboValue(
                OptionsDifficultyBox,
                ReadServerProperty("difficulty", "easy"));

            SelectComboValue(
                OptionsGamemodeBox,
                ReadServerProperty("gamemode", "survival"));

            OptionsMaxPlayersBox.Text =
                ReadServerProperty("max-players", "20");

            OptionsViewDistanceBox.Text =
                ReadServerProperty("view-distance", "10");

            OptionsSimulationDistanceBox.Text =
                ReadServerProperty("simulation-distance", "10");

            OptionsPvpCheck.IsChecked =
                bool.TryParse(ReadServerProperty("pvp", "true"), out bool pvp) && pvp;

            OptionsOnlineModeCheck.IsChecked =
                bool.TryParse(ReadServerProperty("online-mode", "true"), out bool onlineMode)
                && onlineMode;

            OptionsWhitelistCheck.IsChecked =
                bool.TryParse(ReadServerProperty("white-list", "false"), out bool whitelist)
                && whitelist;

            // Load launch configuration.
            string launchType = serverLaunchTypeOrDefault(selectedServer.LaunchType);

            SelectComboValue(
                OptionsLaunchTypeBox,
                launchType);

            OptionsLaunchArgumentsBox.Text =
                selectedServer.LaunchArguments ?? "";

            OptionsLaunchArgumentsBox.IsEnabled =
                launchType == "Arguments";

            LoadServerIconPreview();
        }

        private string serverLaunchTypeOrDefault(string launchType)
        {
            return launchType == "Arguments" ? "Arguments" : "Jar";
        }


        private void UpdateServerProperties(Dictionary<string, string> updates)
        {
            if (selectedServer == null)
                return;

            string path = ServerPropertiesPath;

            List<string> lines = File.Exists(path)
                ? File.ReadAllLines(path).ToList()
                : new List<string>();

            HashSet<string> updatedKeys = new(StringComparer.OrdinalIgnoreCase);
            List<string> newLines = new();

            foreach (string line in lines)
            {
                string trimmed = line.Trim();

                if (trimmed.StartsWith("#"))
                {
                    newLines.Add(line);
                    continue;
                }

                int separator = trimmed.IndexOf('=');

                if (separator < 0)
                {
                    newLines.Add(line);
                    continue;
                }

                string key = trimmed[..separator].Trim();

                if (!updates.TryGetValue(key, out string? value))
                {
                    newLines.Add(line);
                    continue;
                }

                // Replace the first occurrence and skip duplicate entries.
                if (updatedKeys.Add(key))
                    newLines.Add($"{key}={value}");
            }

            foreach (var update in updates)
            {
                if (updatedKeys.Add(update.Key))
                    newLines.Add($"{update.Key}={update.Value}");
            }

            File.WriteAllLines(path, newLines);
        }

        private void SaveServerDisplayName(string newName)
        {
            if (selectedServer == null)
                return;

            string infoPath = Path.Combine(
                selectedServer.FolderPath,
                "server-info.txt");

            List<string> lines = File.Exists(infoPath)
                ? File.ReadAllLines(infoPath).ToList()
                : new List<string>();

            bool nameUpdated = false;

            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].StartsWith("Name:", StringComparison.OrdinalIgnoreCase))
                {
                    lines[i] = $"Name: {newName}";
                    nameUpdated = true;
                    break;
                }
            }

            if (!nameUpdated)
                lines.Insert(0, $"Name: {newName}");

            File.WriteAllLines(infoPath, lines);

            selectedServer.Name = newName;

            ManageServerTitle.Text = newName;
            ManageNameStat.Text = newName;

            ServersList.Items.Refresh();
            UpdateRecentlyStartedPanel();
        }


        private void SaveOptionsButton_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null)
                return;

            if (IsServerRunning(selectedServer.FolderPath))
            {
                MessageBox.Show(
                    "Stop this server before saving its options.",
                    "Server Is Running",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            string newName = OptionsServerNameBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(newName))
            {
                MessageBox.Show(
                    "Please enter a server name.",
                    "Invalid Server Name",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                MessageBox.Show(
                    "The server name contains characters that Windows does not allow.",
                    "Invalid Server Name",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            if (!int.TryParse(OptionsMaxPlayersBox.Text, out int maxPlayers)
                || maxPlayers < 1 || maxPlayers > 1000)
            {
                MessageBox.Show(
                    "Max Players must be a number between 1 and 1000.",
                    "Invalid Max Players",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            if (!int.TryParse(OptionsViewDistanceBox.Text, out int viewDistance)
                || viewDistance < 2 || viewDistance > 32)
            {
                MessageBox.Show(
                    "View Distance must be between 2 and 32.",
                    "Invalid View Distance",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            if (!int.TryParse(OptionsSimulationDistanceBox.Text, out int simulationDistance)
                || simulationDistance < 2 || simulationDistance > 32)
            {
                MessageBox.Show(
                    "Simulation Distance must be between 2 and 32.",
                    "Invalid Simulation Distance",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            bool onlineMode = OptionsOnlineModeCheck.IsChecked == true;

            if (!onlineMode)
            {
                MessageBoxResult result = MessageBox.Show(
                    "Online Mode is being disabled.\n\n" +
                    "This allows players to join without normal Minecraft account authentication. " +
                    "Usernames can be impersonated, which can create security risks, especially " +
                    "if your server is accessible from the internet.\n\n" +
                    "Are you sure you want to continue?",
                    "Security Warning",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (result != MessageBoxResult.Yes)
                    return;
            }

            string difficulty = GetComboValue(OptionsDifficultyBox);
            string gamemode = GetComboValue(OptionsGamemodeBox);

            string launchType =
    (OptionsLaunchTypeBox.SelectedItem as ComboBoxItem)?
    .Content?.ToString() ?? "";
            string launchArguments = OptionsLaunchArgumentsBox.Text.Trim();

            if (launchType != "Jar" && launchType != "Arguments")
            {
                MessageBox.Show(
                    "Please select a valid launch type.",
                    "Invalid Launch Type",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            if (launchType == "Arguments" &&
                string.IsNullOrWhiteSpace(launchArguments))
            {
                MessageBox.Show(
                    "Please enter launch arguments.",
                    "Missing Launch Arguments",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            if (string.IsNullOrWhiteSpace(difficulty)
                || string.IsNullOrWhiteSpace(gamemode))
            {
                MessageBox.Show(
                    "Please select a difficulty and gamemode.",
                    "Missing Settings",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            Dictionary<string, string> updates = new()
            {
                ["motd"] = OptionsMotdBox.Text.Replace("\r", " ").Replace("\n", " "),
                ["difficulty"] = difficulty,
                ["gamemode"] = gamemode,
                ["max-players"] = maxPlayers.ToString(),
                ["view-distance"] = viewDistance.ToString(),
                ["simulation-distance"] = simulationDistance.ToString(),
                ["pvp"] = (OptionsPvpCheck.IsChecked == true).ToString().ToLowerInvariant(),
                ["online-mode"] = onlineMode.ToString().ToLowerInvariant(),
                ["white-list"] = (OptionsWhitelistCheck.IsChecked == true).ToString().ToLowerInvariant()
            };

            try
            {
                UpdateServerProperties(updates);
                SaveServerDisplayName(newName);
                SaveServerLaunchSettings(launchType, launchArguments);
                SavePendingServerIcon();

                MessageBox.Show(
                    "Server options saved successfully!",
                    "Options Saved",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"An error occurred while saving the options:\n\n{ex.Message}",
                    "Save Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void ChooseServerIconButton_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null)
                return;

            OpenFileDialog dialog = new()
            {
                Title = "Choose Server Icon",
                Filter = "Supported Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog() != true)
                return;

            string extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();

            if (extension != ".png" && extension != ".jpg" && extension != ".jpeg")
            {
                MessageBox.Show(
                    "Only PNG and JPEG images are supported.",
                    "Unsupported Image",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                return;
            }

            try
            {
                using FileStream stream = File.OpenRead(dialog.FileName);

                BitmapDecoder decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);

                bool validFormat =
                    (extension == ".png" && decoder is PngBitmapDecoder)
                    || ((extension == ".jpg" || extension == ".jpeg")
                        && decoder is JpegBitmapDecoder);

                if (!validFormat || decoder.Frames.Count == 0)
                {
                    MessageBox.Show(
                        "The selected file is not a valid image of the selected format.",
                        "Invalid Image",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);

                    return;
                }

                pendingServerIconPath = dialog.FileName;
                removeServerIconRequested = false;

                ServerIconPreview.Source = decoder.Frames[0];
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Could not open this image:\n\n{ex.Message}",
                    "Image Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void RemoveServerIconButton_Click(object sender, RoutedEventArgs e)
        {
            pendingServerIconPath = null;
            removeServerIconRequested = true;
            ServerIconPreview.Source = null;
        }

        private void LoadServerIconPreview()
        {
            if (selectedServer == null)
                return;

            string iconPath = Path.Combine(
                selectedServer.FolderPath,
                "server-icon.png");

            if (!File.Exists(iconPath))
            {
                ServerIconPreview.Source = null;
                return;
            }

            try
            {
                BitmapImage image = new();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(iconPath);
                image.EndInit();
                image.Freeze();

                ServerIconPreview.Source = image;
            }
            catch
            {
                ServerIconPreview.Source = null;
            }
        }

        private void SavePendingServerIcon()
        {
            if (selectedServer == null)
                return;

            string iconPath = Path.Combine(
                selectedServer.FolderPath,
                "server-icon.png");

            if (removeServerIconRequested)
            {
                if (File.Exists(iconPath))
                    File.Delete(iconPath);

                pendingServerIconPath = null;
                removeServerIconRequested = false;
                return;
            }

            if (string.IsNullOrWhiteSpace(pendingServerIconPath))
                return;

            using FileStream stream = File.OpenRead(pendingServerIconPath);

            BitmapDecoder decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);

            if (decoder.Frames.Count == 0)
                throw new InvalidDataException("The selected image could not be decoded.");

            BitmapSource source = decoder.Frames[0];

            double scale = Math.Max(
                64.0 / source.PixelWidth,
                64.0 / source.PixelHeight);

            double width = source.PixelWidth * scale;
            double height = source.PixelHeight * scale;

            double x = (64 - width) / 2;
            double y = (64 - height) / 2;

            DrawingVisual visual = new();

            using (DrawingContext drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(
                    Brushes.Transparent,
                    null,
                    new Rect(0, 0, 64, 64));

                drawing.DrawImage(
                    source,
                    new Rect(x, y, width, height));
            }

            RenderTargetBitmap rendered = new(
                64,
                64,
                96,
                96,
                PixelFormats.Pbgra32);

            rendered.Render(visual);

            PngBitmapEncoder encoder = new();
            encoder.Frames.Add(BitmapFrame.Create(rendered));

            string temporaryPath = iconPath + ".tmp";

            using (FileStream output = File.Create(temporaryPath))
            {
                encoder.Save(output);
            }

            if (File.Exists(iconPath))
                File.Delete(iconPath);

            File.Move(temporaryPath, iconPath);

            pendingServerIconPath = null;
            removeServerIconRequested = false;

            LoadServerIconPreview();
        }

        // SERVER PROCESS CONTROL

        private bool IsServerRunning(string folderPath)
        {
            if (!runningServerProcesses.TryGetValue(folderPath, out Process? process))
                return false;

            try
            {
                if (!process.HasExited)
                    return true;
            }
            catch { }

            runningServerProcesses.Remove(folderPath);
            return false;
        }

        private void RefreshServerControls()
        {
            if (selectedServer == null)
                return;

            string folder = selectedServer.FolderPath;
            ServerRuntimeStatus status = serverStatuses.GetValueOrDefault(
                folder, ServerRuntimeStatus.Offline);

            // Preserve Starting while Process.Start() is being called, and
            // preserve Stopping until the shutdown sequence completes.
            // The process Exited event handles unexpected exits.
            if (!IsServerRunning(folder) &&
                status != ServerRuntimeStatus.Starting &&
                status != ServerRuntimeStatus.Stopping)
            {
                status = ServerRuntimeStatus.Offline;
                serverStatuses[folder] = status;
                serverPlayerCounts.Remove(folder);
            }

            string statusText = status switch
            {
                ServerRuntimeStatus.Starting => "Starting...",
                ServerRuntimeStatus.Online => "Online",
                ServerRuntimeStatus.Stopping => "Stopping...",
                _ => "Offline"
            };

            bool online = status == ServerRuntimeStatus.Online;
            bool transitioning = status == ServerRuntimeStatus.Starting ||
                                 status == ServerRuntimeStatus.Stopping;

            StartStopButton.Content = status switch
            {
                ServerRuntimeStatus.Starting => "Starting...",
                ServerRuntimeStatus.Stopping => "Stopping...",
                ServerRuntimeStatus.Online => "Stop",
                _ => "Start"
            };

            StartStopButton.Background = status switch
            {
                ServerRuntimeStatus.Online => Brushes.Firebrick,
                ServerRuntimeStatus.Starting or ServerRuntimeStatus.Stopping => Brushes.DarkGoldenrod,
                _ => Brushes.ForestGreen
            };

            StartStopButton.IsEnabled = !transitioning;

            RestartServerButton.IsEnabled = online;
            ConsoleCommandBox.IsEnabled = online;

            ConsoleStatusText.Text = statusText;
            ManageStatusStat.Text = statusText;

            ConsoleStatusText.Foreground = online
                ? Brushes.LightGreen
                : transitioning ? Brushes.Gold : Brushes.Salmon;

            ManageStatusStat.Foreground = ConsoleStatusText.Foreground;

            ManagePlayersStat.Text = online
                ? serverPlayerCounts.GetValueOrDefault(folder, 0).ToString()
                : "--";

            UpdateDashboardOnlineCount();

            UpdateRecentlyStartedPanel();
        }


        private void ProcessServerOutput(string folder, string line)
        {
            var match = Regex.Match(
                line,
                @"There are\s+(\d+)\s+of a max",
                RegexOptions.IgnoreCase
            );

            if (match.Success)
            {
                if (int.TryParse(match.Groups[1].Value, out int count))
                {
                    serverPlayerCounts[folder] = count;

                    int pending = automaticListRequests.GetValueOrDefault(folder, 0);

                    if (pending > 0)
                    {
                        automaticListRequests[folder] = pending - 1;
                    }
                    else
                    {
                        AppendConsoleLine(folder, line);
                    }

                    RefreshServerControls();
                    return;
                }
            }

            AppendConsoleLine(folder, line);

            if (line.Contains("Done (", StringComparison.OrdinalIgnoreCase))
            {
                serverStatuses[folder] = ServerRuntimeStatus.Online;
                serverPlayerCounts[folder] = 0;
                RecordRecentlyStartedServer(folder);

                RefreshServerControls();

                if (runningServerProcesses.TryGetValue(folder, out Process? process))
                    RequestAutomaticPlayerCount(folder, process);

                return;
            }

            if (line.Contains(" joined the game", StringComparison.OrdinalIgnoreCase) ||
                line.Contains(" left the game", StringComparison.OrdinalIgnoreCase))
            {
                RefreshServerControls();
            }
        }

        private void PollOnlineServerPlayerCounts()
        {
            foreach (var entry in serverStatuses.ToList())
            {
                if (entry.Value != ServerRuntimeStatus.Online)
                    continue;

                if (!runningServerProcesses.TryGetValue(entry.Key, out Process? process))
                    continue;

                if (process.HasExited)
                    continue;

                RequestAutomaticPlayerCount(entry.Key, process);
            }
        }

        private void UpdateDashboardOnlineCount()
        {
            // Count only servers that have completed Minecraft startup.
            // A Java process that is still Starting is not Online yet.
            int online = serverStatuses.Count(entry =>
                entry.Value == ServerRuntimeStatus.Online && IsServerRunning(entry.Key));
            DashboardOnlineServersText.Text = online.ToString();
        }

        private async void StartStopServer_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null || isInstalling)
                return;

            if (IsServerRunning(selectedServer.FolderPath))
                await StopServerAsync(selectedServer.FolderPath);
            else
                await StartServerAsync(selectedServer);

            RefreshServerControls();
        }

        private async void RestartServer_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null || isInstalling)
                return;

            string folder = selectedServer.FolderPath;
            if (IsServerRunning(folder))
            {
                bool stopped = await StopServerAsync(folder);
                if (!stopped)
                    return;
            }

            await StartServerAsync(selectedServer);
            RefreshServerControls();
        }


        private async Task StartServerAsync(ServerEntry server)
        {
            string folder = Path.GetFullPath(server.FolderPath);

            if (!Directory.Exists(folder))
            {
                MessageBox.Show(
                    "BlockHost couldn't find this server's folder.",
                    "Server Folder Not Found",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (server.LaunchType == "Jar" &&
                !File.Exists(Path.Combine(folder, "server.jar")))
            {
                MessageBox.Show(
                    "BlockHost couldn't find server.jar in this server folder.",
                    "Server JAR Not Found",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (IsServerRunning(folder))
                return;

            int javaMajor;

            try
            {
                javaMajor = GetRequiredJavaMajor(server.Version);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Java Requirement Unknown",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string javaExe = GetJavaExecutablePath(javaMajor);

            if (!File.Exists(javaExe) || !await IsJavaExecutableWorkingAsync(javaExe))
            {
                MessageBox.Show(
                    $"BlockHost cannot find a working Java {javaMajor} runtime for this server.\n\n" +
                    "Return to Create Server and install the required runtime, or reinstall it if the folder is damaged.",
                    "Java Runtime Missing",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string eulaPath = Path.Combine(folder, "eula.txt");

            if (!File.Exists(eulaPath) ||
                !File.ReadAllText(eulaPath).Contains(
                    "eula=true", StringComparison.OrdinalIgnoreCase))
            {
                MessageBoxResult answer = MessageBox.Show(
                    "Minecraft requires you to accept its EULA before starting a server.\n\n" +
                    "Read the EULA at https://aka.ms/MinecraftEULA.\n\n" +
                    "Choose Yes only if you have read it and agree. BlockHost will then record eula=true.",
                    "Minecraft EULA",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (answer != MessageBoxResult.Yes)
                    return;

                File.WriteAllText(eulaPath, "#Minecraft server EULA\neula=true\n");
            }

            try
            {
                // Refresh the BlockSync manifest before starting the server.
                AppendConsoleLine(folder, "Updating BlockSync manifest...");

                try
                {
                    BlockSyncManifest manifest =
                        await BlockSyncManifestService.GenerateAsync(
                            folder,
                            server.Name,
                            server.Software,
                            server.Version);

                    AppendConsoleLine(
                        folder,
                        $"BlockSync manifest updated. {manifest.Mods.Count} mods found.");
                }
                catch (Exception manifestException)
                {
                    AppendConsoleLine(
                        folder,
                        "WARNING: Could not update BlockSync manifest: " +
                        manifestException.Message);
                }

                AppendConsoleLine(
                    folder,
                    $"Starting Minecraft server with Java {javaMajor}...");

                ProcessStartInfo startInfo = new()
                {
                    FileName = javaExe,
                    WorkingDirectory = folder,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };


                startInfo.ArgumentList.Add("-Xms512M");
                startInfo.ArgumentList.Add("-Xmx2G");

                if (server.LaunchType == "Jar")
                {
                    startInfo.ArgumentList.Add("-jar");
                    startInfo.ArgumentList.Add("server.jar");
                }
                else if (server.LaunchType == "Arguments")
                {
                    List<string> arguments =
                        SplitCommandLineArguments(server.LaunchArguments);

                    if (arguments.Count == 0)
                        throw new Exception("No launch arguments were provided.");

                    foreach (string argument in arguments)
                    {
                        startInfo.ArgumentList.Add(argument);
                    }
                }
                else
                {
                    throw new Exception(
                        $"Unsupported launch type: {server.LaunchType}");
                }

                if (!startInfo.ArgumentList.Contains("nogui"))
                    startInfo.ArgumentList.Add("nogui");


                Process process = new()
                {
                    StartInfo = startInfo,
                    EnableRaisingEvents = true
                };

                process.OutputDataReceived += (_, args) =>
                {
                    if (args.Data != null)
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                            ProcessServerOutput(folder, args.Data)));
                    }
                };

                process.ErrorDataReceived += (_, args) =>
                {
                    if (args.Data != null)
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                            ProcessServerOutput(folder, args.Data)));
                    }
                };

                process.Exited += (_, _) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        runningServerProcesses.Remove(folder);
                        serverStatuses[folder] = ServerRuntimeStatus.Offline;
                        serverPlayerCounts.Remove(folder);

                        AppendConsoleLine(folder, "Server process exited.");
                        UpdateDashboardOnlineCount();

                        if (selectedServer?.FolderPath.Equals(
                            folder, StringComparison.OrdinalIgnoreCase) == true)
                        {
                            RefreshServerControls();
                        }
                    }));
                };

                serverStatuses[folder] = ServerRuntimeStatus.Starting;
                serverPlayerCounts.Remove(folder);
                RefreshServerControls();

                if (!process.Start())
                    throw new Exception("Windows could not start the Java process.");

                runningServerProcesses[folder] = process;

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                AppendConsoleLine(
                    folder,
                    "Java process started. Waiting for Minecraft...");

                RefreshServerControls();
                UpdateDashboardOnlineCount();
            }
            catch (Exception ex)
            {
                serverStatuses[folder] = ServerRuntimeStatus.Offline;
                serverPlayerCounts.Remove(folder);

                AppendConsoleLine(folder, "Start failed: " + ex.Message);
                RefreshServerControls();
                UpdateDashboardOnlineCount();

                MessageBox.Show(
                    "Could not start the server:\n\n" + ex.Message,
                    "Start Failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }


        private async Task<bool> StopServerAsync(string folder)
        {
            if (!runningServerProcesses.TryGetValue(folder, out Process? process))
            {
                serverStatuses[folder] = ServerRuntimeStatus.Offline;
                serverPlayerCounts.Remove(folder);
                UpdateDashboardOnlineCount();
                return true;
            }

            try
            {
                if (process.HasExited)
                {
                    runningServerProcesses.Remove(folder);
                    serverStatuses[folder] = ServerRuntimeStatus.Offline;
                    serverPlayerCounts.Remove(folder);
                    UpdateDashboardOnlineCount();

                    if (selectedServer?.FolderPath.Equals(
                        folder, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        RefreshServerControls();
                    }

                    return true;
                }

                // STEP 7: Display Stopping while Minecraft shuts down.
                serverStatuses[folder] = ServerRuntimeStatus.Stopping;
                serverPlayerCounts.Remove(folder);

                if (selectedServer?.FolderPath.Equals(
                    folder, StringComparison.OrdinalIgnoreCase) == true)
                {
                    RefreshServerControls();
                }

                AppendConsoleLine(folder, "Sending stop command...");
                await process.StandardInput.WriteLineAsync("stop");
                bool exited = await Task.Run(() => process.WaitForExit(30000));

                if (!exited)
                {
                    MessageBoxResult force = MessageBox.Show(
                        "The server did not stop within 30 seconds.\n\nForce-closing it may cause world data loss. Do you want to force close it?",
                        "Server Did Not Stop", MessageBoxButton.YesNo, MessageBoxImage.Warning);

                    if (force != MessageBoxResult.Yes)
                    {
                        // The server is still running, so restore Online and
                        // request a fresh player count from Minecraft.
                        serverStatuses[folder] = ServerRuntimeStatus.Online;
                        serverPlayerCounts[folder] = 0;

                        if (selectedServer?.FolderPath.Equals(
                            folder, StringComparison.OrdinalIgnoreCase) == true)
                        {
                            RefreshServerControls();
                        }

                        RequestAutomaticPlayerCount(folder, process);
                        UpdateDashboardOnlineCount();
                        return false;
                    }

                    process.Kill(true);
                    await process.WaitForExitAsync();
                }

                runningServerProcesses.Remove(folder);
                serverStatuses[folder] = ServerRuntimeStatus.Offline;
                serverPlayerCounts.Remove(folder);

                AppendConsoleLine(folder, "Server stopped.");
                UpdateDashboardOnlineCount();

                if (selectedServer?.FolderPath.Equals(
                    folder, StringComparison.OrdinalIgnoreCase) == true)
                {
                    RefreshServerControls();
                }

                return true;
            }
            catch (Exception ex)
            {
                AppendConsoleLine(folder, "Stop failed: " + ex.Message);

                // If stopping failed but Java is still alive, restore Online.
                if (!process.HasExited)
                {
                    serverStatuses[folder] = ServerRuntimeStatus.Online;
                    if (!serverPlayerCounts.ContainsKey(folder))
                        serverPlayerCounts[folder] = 0;

                    try { process.StandardInput.WriteLine("list"); } catch { }
                }
                else
                {
                    runningServerProcesses.Remove(folder);
                    serverStatuses[folder] = ServerRuntimeStatus.Offline;
                    serverPlayerCounts.Remove(folder);
                }

                UpdateDashboardOnlineCount();
                if (selectedServer?.FolderPath.Equals(
                    folder, StringComparison.OrdinalIgnoreCase) == true)
                {
                    RefreshServerControls();
                }

                MessageBox.Show("Could not stop the server:\n\n" + ex.Message,
                    "Stop Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        // CONSOLE

        private void AppendConsoleLine(string folder, string line)
        {
            if (!consoleHistory.TryGetValue(folder, out Queue<string>? history))
            {
                history = new Queue<string>();
                consoleHistory[folder] = history;
            }

            history.Enqueue(line);
            while (history.Count > 300)
                history.Dequeue();

            if (selectedServer?.FolderPath.Equals(folder, StringComparison.OrdinalIgnoreCase) == true)
            {
                ConsoleOutput.Text = string.Join(Environment.NewLine, history);
                ConsoleOutput.ScrollToEnd();
            }
        }

        private void LoadConsoleHistory()
        {
            ConsoleOutput.Clear();
            if (selectedServer == null)
                return;

            if (consoleHistory.TryGetValue(selectedServer.FolderPath, out Queue<string>? history))
                ConsoleOutput.Text = string.Join(Environment.NewLine, history);

            ConsoleOutput.ScrollToEnd();
        }

        private void SendCommand_Click(object sender, RoutedEventArgs e) => SendConsoleCommand();

        private void ConsoleCommandBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                SendConsoleCommand();
                e.Handled = true;
            }
        }

        private void SendConsoleCommand()
        {
            if (selectedServer == null || !IsServerRunning(selectedServer.FolderPath))
                return;

            string command = ConsoleCommandBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(command))
                return;

            if (!runningServerProcesses.TryGetValue(selectedServer.FolderPath, out Process? process))
                return;

            try
            {
                process.StandardInput.WriteLine(command);
                AppendConsoleLine(selectedServer.FolderPath, "> " + command);
                ConsoleCommandBox.Clear();
            }
            catch (Exception ex)
            {
                AppendConsoleLine(selectedServer.FolderPath, "Command failed: " + ex.Message);
            }
        }

        private async void DeleteServer_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null)
                return;

            ServerEntry server = selectedServer;
            MessageBoxResult confirm = MessageBox.Show(
                $"Permanently delete '{server.Name}' and ALL files inside its folder, including its world?\n\nThis cannot be undone.",
                "Delete Server", MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
                return;

            string root = Path.GetFullPath(ServersDirectory)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string target = Path.GetFullPath(server.FolderPath);

            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("Safety check failed: this folder is not inside BlockHost's Servers directory.",
                    "Delete Blocked", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (IsServerRunning(target))
            {
                bool stopped = await StopServerAsync(target);
                if (!stopped)
                    return;
            }

            try
            {
                Directory.Delete(target, true);
                selectedServer = null;
                ManageServerContent.Visibility = Visibility.Collapsed;
                MyServersContent.Visibility = Visibility.Visible;
                LoadServers();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not delete the server:\n\n" + ex.Message,
                    "Delete Failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // FILE BROWSER

        private sealed class FileEntry
        {
            public string DisplayName { get; set; } = "";
            public string FullPath { get; set; } = "";
            public string Icon { get; set; } = "";
            public string Details { get; set; } = "";
            public string ActionLabel { get; set; } = "";
            public bool IsDirectory { get; set; }
        }

        private void LoadFiles()
        {
            if (selectedServer == null || string.IsNullOrWhiteSpace(currentFilesDirectory))
                return;

            try
            {
                string serverRoot = Path.GetFullPath(selectedServer.FolderPath);
                string current = Path.GetFullPath(currentFilesDirectory);

                if (!IsInsideServerFolder(serverRoot, current) &&
                    !current.Equals(serverRoot, StringComparison.OrdinalIgnoreCase))
                    current = serverRoot;

                if (!Directory.Exists(current))
                    current = serverRoot;

                currentFilesDirectory = current;
                List<FileEntry> entries = new();

                foreach (string path in Directory.GetFileSystemEntries(current))
                {
                    try
                    {
                        bool isDirectory = Directory.Exists(path);
                        string name = Path.GetFileName(path);
                        string details;
                        string icon;
                        string action;

                        if (isDirectory)
                        {
                            int count = 0;
                            try { count = Directory.GetFileSystemEntries(path).Length; } catch { }
                            details = $"{count} item{(count == 1 ? "" : "s")}";
                            icon = "📁";
                            action = "Open folder";
                        }
                        else
                        {
                            FileInfo fi = new(path);
                            details = $"{FormatBytes(fi.Length)}  •  {fi.LastWriteTime:g}";
                            icon = GetFileIcon(fi.Extension);
                            action = "Open file";
                        }

                        entries.Add(new FileEntry
                        {
                            DisplayName = name,
                            FullPath = path,
                            Icon = icon,
                            Details = details,
                            ActionLabel = action,
                            IsDirectory = isDirectory
                        });
                    }
                    catch { }
                }

                FilesList.ItemsSource = entries.OrderByDescending(x => x.IsDirectory)
                    .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
                FilesEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                FilesPathText.Text = current;
                FilesUpButton.IsEnabled = !current.Equals(serverRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show("BlockHost does not have permission to read this folder.",
                    "Folder Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not read this folder:\n\n" + ex.Message,
                    "File Browser Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static bool IsInsideServerFolder(string root, string candidate)
        {
            string normalizedRoot = Path.GetFullPath(root).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string normalizedCandidate = Path.GetFullPath(candidate).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return normalizedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
        }

        private static string GetFileIcon(string extension) => extension.ToLowerInvariant() switch
        {
            ".jar" => "☕",
            ".json" => "📋",
            ".txt" => "📄",
            ".properties" => "⚙",
            ".yml" or ".yaml" => "📋",
            ".log" => "📝",
            ".zip" or ".gz" or ".rar" => "📦",
            ".png" or ".jpg" or ".jpeg" => "🖼",
            ".dat" or ".mca" => "💾",
            _ => "📄"
        };

        private void FileEntry_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not FileEntry entry || selectedServer == null)
                return;

            string root = Path.GetFullPath(selectedServer.FolderPath);
            string target = Path.GetFullPath(entry.FullPath);
            if (!IsInsideServerFolder(root, target))
            {
                MessageBox.Show("That item is outside the selected server folder.",
                    "Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (entry.IsDirectory)
            {
                currentFilesDirectory = target;
                LoadFiles();
                return;
            }

            string extension = Path.GetExtension(target).ToLowerInvariant();
            string[] blocked = [".exe", ".bat", ".cmd", ".com", ".scr", ".ps1", ".vbs", ".js", ".msi", ".jar"];

            try
            {
                if (blocked.Contains(extension))
                {
                    MessageBox.Show("BlockHost won't execute programs or scripts from the Files tab.\n\nThe item will be selected in File Explorer.",
                        "Opening Restricted", MessageBoxButton.OK, MessageBoxImage.Information);
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{target}\"",
                        UseShellExecute = true
                    });
                    return;
                }

                Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Windows could not open this file.\n\n" + ex.Message,
                    "Open File Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void FilesUp_Click(object sender, RoutedEventArgs e)
        {
            if (selectedServer == null || string.IsNullOrWhiteSpace(currentFilesDirectory))
                return;

            string root = Path.GetFullPath(selectedServer.FolderPath);
            string current = Path.GetFullPath(currentFilesDirectory);
            if (current.Equals(root, StringComparison.OrdinalIgnoreCase))
                return;

            DirectoryInfo? parent = Directory.GetParent(current);
            currentFilesDirectory = parent == null || (!IsInsideServerFolder(root, parent.FullName) &&
                !parent.FullName.Equals(root, StringComparison.OrdinalIgnoreCase))
                ? root : parent.FullName;
            LoadFiles();
        }

        private void RefreshFiles_Click(object sender, RoutedEventArgs e) => LoadFiles();

        // JAVA RUNTIME MANAGEMENT

        private sealed record JavaPackage(string DownloadUrl, string Sha256, string FileName);

        private static int GetRequiredJavaMajor(string minecraftVersion)
        {
            string[] pieces = minecraftVersion.Split('.');
            if (pieces.Length < 2 ||
                !int.TryParse(pieces[0], out int major) ||
                !int.TryParse(pieces[1], out int minor))
                throw new Exception($"BlockHost cannot determine the Java requirement for Minecraft {minecraftVersion}.");

            if (major == 26 && minor >= 1)
                return 25;

            if (major == 1)
            {
                int patch = pieces.Length >= 3 && int.TryParse(pieces[2], out int parsedPatch)
                    ? parsedPatch : 0;

                if (minor >= 20)
                    return minor == 20 && patch <= 4 ? 17 : 21;

                if (minor >= 18)
                    return 17;

                if (minor == 17)
                    return 17;

                if (minor >= 7)
                    return 8;
            }

            throw new Exception(
                $"Minecraft {minecraftVersion} is outside BlockHost's currently supported Java mapping. " +
                "The installer will not guess which Java version is safe to use.");
        }

        private string GetJavaExecutablePath(int javaMajor)
        {
            return Path.Combine(JavaRuntimesDirectory, javaMajor.ToString(), "bin", "java.exe");
        }

        private async Task<bool> IsJavaExecutableWorkingAsync(string javaExe)
        {
            if (!File.Exists(javaExe))
                return false;

            try
            {
                using Process process = new();
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = javaExe,
                    Arguments = "-version",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                if (!process.Start())
                    return false;

                Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
                Task<string> errorTask = process.StandardError.ReadToEndAsync();

                bool exited = await Task.Run(() => process.WaitForExit(15000));
                if (!exited)
                {
                    try { process.Kill(true); } catch { }
                    return false;
                }

                await Task.WhenAll(outputTask, errorTask);
                return process.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private async Task<bool> EnsureJavaRuntimeAsync(int javaMajor)
        {
            string javaExe = GetJavaExecutablePath(javaMajor);

            if (await IsJavaExecutableWorkingAsync(javaExe))
                return true;

            string installDirectory = Path.Combine(JavaRuntimesDirectory, javaMajor.ToString());

            MessageBoxResult consent = MessageBox.Show(
                $"BlockHost needs Java {javaMajor} to run this Minecraft server.\n\n" +
                $"Java will be downloaded from Eclipse Adoptium and installed here:\n{installDirectory}\n\n" +
                "The download will be verified before installation. Do you allow BlockHost to download and install this runtime?",
                $"Install Java {javaMajor}", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (consent != MessageBoxResult.Yes)
            {
                InstallationStepText.Text = "Java installation cancelled.";
                InstallationProgressText.Text = "Server installation was cancelled.";
                CreationStatus.Foreground = Brushes.Orange;
                CreationStatus.Text = "Installation cancelled because the required Java runtime was not installed.";
                return false;
            }

            Directory.CreateDirectory(JavaRuntimesDirectory);

            InstallationStepText.Text = $"Downloading Java {javaMajor} runtime...";
            InstallationProgressBar.IsIndeterminate = true;
            InstallationProgressText.Text = "Getting the official runtime package details...";

            JavaPackage package = await GetAdoptiumPackageAsync(javaMajor);
            string temporaryRoot = Path.Combine(JavaRuntimesDirectory,
                $".{javaMajor}.installing-{Guid.NewGuid():N}");
            string archivePath = Path.Combine(temporaryRoot, package.FileName);
            string extractPath = Path.Combine(temporaryRoot, "extracted");
            string? backupDirectory = null;

            try
            {
                Directory.CreateDirectory(extractPath);

                InstallationProgressBar.IsIndeterminate = false;
                InstallationProgressBar.Value = 0;

                Progress<DownloadProgress> downloadProgress = new(p =>
                {
                    if (p.TotalBytes is > 0)
                    {
                        double percent = p.DownloadedBytes * 100.0 / p.TotalBytes.Value;
                        InstallationProgressBar.IsIndeterminate = false;
                        InstallationProgressBar.Value = Math.Min(100, percent);
                        InstallationProgressText.Text =
                            $"{percent:0.0}%  •  {FormatBytes(p.DownloadedBytes)} / {FormatBytes(p.TotalBytes.Value)}";
                    }
                    else
                    {
                        InstallationProgressBar.IsIndeterminate = true;
                        InstallationProgressText.Text = $"{FormatBytes(p.DownloadedBytes)} downloaded";
                    }
                });

                await DownloadFileWithProgressAsync(package.DownloadUrl, archivePath, downloadProgress);

                InstallationStepText.Text = $"Verifying Java {javaMajor} download...";
                InstallationProgressBar.IsIndeterminate = true;
                InstallationProgressText.Text = "Checking SHA-256 checksum...";

                string actualHash;
                await using (FileStream hashStream = File.OpenRead(archivePath))
                {
                    byte[] hash = await SHA256.HashDataAsync(hashStream);
                    actualHash = Convert.ToHexString(hash);
                }

                if (!actualHash.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("The Java download failed its SHA-256 integrity check. The runtime was not installed.");

                InstallationStepText.Text = $"Extracting Java {javaMajor}...";
                InstallationProgressBar.IsIndeterminate = true;
                InstallationProgressText.Text = "Extracting runtime files...";

                await Task.Run(() => ZipFile.ExtractToDirectory(archivePath, extractPath));

                string? extractedJava = Directory.GetFiles(extractPath, "java.exe", SearchOption.AllDirectories)
                    .FirstOrDefault(path => path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
                        StringComparison.OrdinalIgnoreCase));

                if (string.IsNullOrWhiteSpace(extractedJava))
                    throw new Exception("The downloaded Java package did not contain bin\\java.exe.");

                string binDirectory = Path.GetDirectoryName(extractedJava)!;
                string runtimeHome = Directory.GetParent(binDirectory)!.FullName;

                InstallationStepText.Text = $"Testing Java {javaMajor} runtime...";
                InstallationProgressText.Text = "Checking that java.exe starts correctly...";

                if (!await IsJavaExecutableWorkingAsync(extractedJava))
                    throw new Exception("The downloaded Java runtime could not start. It has not been installed.");

                string finalDirectory = installDirectory;
                if (Directory.Exists(finalDirectory))
                {
                    backupDirectory = finalDirectory + ".backup-" + Guid.NewGuid().ToString("N");
                    Directory.Move(finalDirectory, backupDirectory);
                }

                try
                {
                    Directory.Move(runtimeHome, finalDirectory);

                    string installedJava = GetJavaExecutablePath(javaMajor);
                    if (!await IsJavaExecutableWorkingAsync(installedJava))
                        throw new Exception("Java failed its final test after being moved into the runtime folder.");

                    if (backupDirectory != null && Directory.Exists(backupDirectory))
                        Directory.Delete(backupDirectory, true);
                }
                catch
                {
                    if (Directory.Exists(finalDirectory))
                        Directory.Delete(finalDirectory, true);

                    if (backupDirectory != null && Directory.Exists(backupDirectory))
                    {
                        Directory.Move(backupDirectory, finalDirectory);
                        backupDirectory = null;
                    }

                    throw;
                }

                InstallationProgressBar.IsIndeterminate = false;
                InstallationProgressBar.Value = 100;
                InstallationProgressText.Text = $"Java {javaMajor} installed and verified.";
                return true;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(temporaryRoot))
                        Directory.Delete(temporaryRoot, true);
                }
                catch { }

                if (backupDirectory != null && Directory.Exists(backupDirectory))
                {
                    // A backup is intentionally retained if cleanup/rollback encountered a problem.
                    AppendConsoleLine(installDirectory, "A previous Java runtime backup remains at: " + backupDirectory);
                }
            }
        }

        private async Task<JavaPackage> GetAdoptiumPackageAsync(int javaMajor)
        {
            // Prefer a JRE package. Fall back to a JDK package if Adoptium does not publish a JRE for this feature release.
            foreach (string imageType in new[] { "jre", "jdk" })
            {
                string url =
                    $"https://api.adoptium.net/v3/assets/latest/{javaMajor}/hotspot?architecture=x64&image_type={imageType}&os=windows&vendor=eclipse";

                try
                {
                    using JsonDocument document = await GetJsonAsync(url);
                    if (document.RootElement.ValueKind != JsonValueKind.Array ||
                        document.RootElement.GetArrayLength() == 0)
                        continue;

                    JsonElement binary = document.RootElement[0].GetProperty("binary");
                    JsonElement package = binary.GetProperty("package");

                    string? download = package.GetProperty("link").GetString();
                    string? checksum = package.GetProperty("checksum").GetString();
                    string? fileName = package.GetProperty("name").GetString();

                    if (!string.IsNullOrWhiteSpace(download) &&
                        !string.IsNullOrWhiteSpace(checksum) &&
                        !string.IsNullOrWhiteSpace(fileName))
                    {
                        return new JavaPackage(download, checksum, Path.GetFileName(fileName));
                    }
                }
                catch (HttpRequestException)
                {
                    // Some feature releases may not have a JRE package.
                    // Continue and try the JDK archive instead.
                }
            }

            throw new Exception(
                $"Eclipse Adoptium did not return a Windows x64 Java {javaMajor} runtime package. " +
                "No Java files were installed.");
        }


        private async void GenerateBlockSyncManifest_Click(object sender, RoutedEventArgs e)
        {
            Button? manifestButton = sender as Button;

            if (manifestButton != null)
                manifestButton.IsEnabled = false;

            try
            {
                if (selectedServer == null)
                    return;

                ModsResultsStatus.Text = "Scanning mods and calculating SHA-256 hashes...";

                BlockSyncManifest manifest = await BlockSyncManifestService.GenerateAsync(
                    selectedServer.FolderPath,
                    selectedServer.Name,
                    selectedServer.Software,
                    selectedServer.Version);

                string manifestPath = Path.Combine(
                    selectedServer.FolderPath,
                    "blocksync-manifest.json");

                ModsResultsStatus.Text =
                    $"Manifest generated successfully • {manifest.Mods.Count} mods";

                MessageBox.Show(
                    $"BlockSync manifest generated!\n\n" +
                    $"Server: {manifest.ServerName}\n" +
                    $"Minecraft: {manifest.MinecraftVersion}\n" +
                    $"Software: {manifest.Software}\n" +
                    $"Mods found: {manifest.Mods.Count}\n\n" +
                    $"Location:\n{manifestPath}",
                    "BlockHost — BlockSync",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModsResultsStatus.Text = "Manifest generation failed.";

                MessageBox.Show(
                    "Could not generate the BlockSync manifest:\n\n" + ex.Message,
                    "BlockSync Manifest Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                if (manifestButton != null)
                    manifestButton.IsEnabled = true;
            }
        }


        // SERVER DIRECTORY AND NAVIGATION

        private void InitializeSettingsDetails()
        {
            string installationDirectory = AppContext.BaseDirectory
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            InstallationLocationText.Text = installationDirectory;
            ServerStorageLocationText.Text = ServersDirectory;
            WindowsUserText.Text = Environment.UserName;
        }

        private string GetServersDirectory()
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string path = Path.Combine(documents, "BlockHost", "Servers");
            Directory.CreateDirectory(path);
            return path;
        }

        private void NavigationButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button)
                return;

            string page = button.Tag?.ToString() ?? "Dashboard";
            SetActiveNavigation(page);

            DashboardContent.Visibility = Visibility.Collapsed;
            CreateServerContent.Visibility = Visibility.Collapsed;
            MyServersContent.Visibility = Visibility.Collapsed;
            ManageServerContent.Visibility = Visibility.Collapsed;
            SettingsContent.Visibility = Visibility.Collapsed;
            NetworkingContent.Visibility = Visibility.Collapsed;
            PlaceholderContent.Visibility = Visibility.Collapsed;

            switch (page)
            {
                case "Dashboard":
                    DashboardContent.Visibility = Visibility.Visible;
                    break;
                case "My Servers":
                    MyServersContent.Visibility = Visibility.Visible;
                    LoadServers();
                    break;
                case "Create Server":
                    CreateServerContent.Visibility = Visibility.Visible;
                    CreationStatus.Text = "";
                    CreationStatus.Foreground = new SolidColorBrush(Color.FromRgb(72, 217, 138));
                    break;
                case "Settings":
                    SettingsContent.Visibility = Visibility.Visible;
                    break;
                case "Networking":
                    NetworkingContent.Visibility = Visibility.Visible;
                    RefreshPlayitCard();
                    break;
                default:
                    PlaceholderContent.Visibility = Visibility.Visible;
                    PageTitle.Text = page;
                    PageDescription.Text = page switch
                    {
                        "Mods & Plugins" => "Discover and manage mods and plugins.",
                        "Networking" => "Manage your Playit.gg connections.",
                        "Backups" => "Protect and restore your server worlds.",
                        "Archived Servers" => "Manage your archived server instances.",
                        "Settings" => "Configure your BlockHost application.",
                        _ => "Welcome to BlockHost."
                    };
                    break;
            }
        }

        private void OpenPlayitLink(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "BlockHost could not open the Playit.gg page.\n\n" + ex.Message,
                    "Could Not Open Link",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private void OpenPlayitWebsite_Click(object sender, RoutedEventArgs e)
        {
            OpenPlayitLink("https://playit.gg/");
        }

        private void RefreshPlayitCard()
        {
            string? shortcutPath = FindPlayitShortcut();
            bool isInstalled = !string.IsNullOrWhiteSpace(shortcutPath);

            PlayitAppTitle.Text = isInstalled ? "Playit is installed" : "Playit is not installed";
            PlayitAppDescription.Text = isInstalled
                ? "Playit was detected on this computer. Open the Playit application to manage your agent."
                : "BlockHost couldn't find the Playit application. Download the official Windows installer to get started.";

            PlayitActionButton.Content = isInstalled ? "Open Playit" : "Download Playit";
            PlayitActionButton.IsEnabled = true;
            PlayitActionButton.Tag = shortcutPath;
        }

        private string? FindPlayitShortcut()
        {
            string[] programFolders =
            {
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                    "Programs"),
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    "Programs")
            };

            foreach (string folder in programFolders.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!Directory.Exists(folder))
                        continue;

                    string? shortcut = Directory
                        .EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories)
                        .FirstOrDefault(path =>
                            Path.GetFileNameWithoutExtension(path)
                                .Contains("playit", StringComparison.OrdinalIgnoreCase));

                    if (shortcut != null)
                        return shortcut;
                }
                catch (UnauthorizedAccessException)
                {
                    // Continue and check the other Start Menu location.
                }
                catch (IOException)
                {
                    // Continue and check the other Start Menu location.
                }
            }

            return null;
        }

        private void PlayitActionButton_Click(object sender, RoutedEventArgs e)
        {
            string? shortcutPath = FindPlayitShortcut();

            if (shortcutPath == null)
            {
                RefreshPlayitCard();
                OpenPlayitLink("https://playit.gg/download/windows");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = shortcutPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "BlockHost could not open the Playit application.\n\n" + ex.Message,
                    "Could Not Open Playit",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private void UninstallBlockHost_Click(object sender, RoutedEventArgs e)
        {
            List<string> runningServers = runningServerProcesses
                .Where(entry => !entry.Value.HasExited)
                .Select(entry => Path.GetFileName(entry.Key))
                .ToList();

            if (runningServers.Count > 0)
            {
                MessageBox.Show(
                    this,
                    "Please stop all running Minecraft servers before uninstalling BlockHost.\\n\\n" +
                    "Currently running: " + string.Join(", ", runningServers),
                    "Servers Still Running",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string uninstallerPath = Path.Combine(AppContext.BaseDirectory, "unins000.exe");

            if (!File.Exists(uninstallerPath))
            {
                MessageBox.Show(
                    this,
                    "The Windows uninstaller could not be found.\\n\\n" +
                    "This button is available in an installed copy of BlockHost. " +
                    "If you are running from Visual Studio, use the installed-app entry in Windows Settings instead.",
                    "Uninstaller Not Found",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = uninstallerPath,
                    UseShellExecute = true
                });

                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    this,
                    "BlockHost could not start its uninstaller.\\n\\n" + ex.Message,
                    "Could Not Start Uninstaller",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void SetActiveNavigation(string activePage)
        {
            foreach (Button button in navigationButtons)
            {
                bool active = button.Tag?.ToString() == activePage;
                button.Background = active
                    ? new SolidColorBrush(Color.FromRgb(32, 54, 44))
                    : Brushes.Transparent;
                button.Foreground = active
                    ? new SolidColorBrush(Color.FromRgb(66, 219, 136))
                    : new SolidColorBrush(Color.FromRgb(154, 169, 183));
            }
        }

        private void BrowseLocation_Click(object sender, RoutedEventArgs e)
        {
            OpenFolderDialog dialog = new()
            {
                Title = "Choose your Servers folder",
                Multiselect = false
            };

            if (dialog.ShowDialog(this) == true)
                LocationBox.Text = dialog.FolderName;
        }

        // CREATE AND INSTALL SERVER


        private async void CreateServer_Click(object sender, RoutedEventArgs e)
        {
            if (isInstalling)
                return;

            string name = ServerNameBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(name))
            {
                ShowError("Please enter a server name.");
                return;
            }

            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                ShowError("The server name contains invalid characters.");
                return;
            }

            if (SoftwareBox.SelectedItem is not ComboBoxItem softwareItem)
            {
                ShowError("Please select server software.");
                return;
            }

            string software = softwareItem.Content?.ToString() ?? "Unknown";

            if (software != "Vanilla" &&
    software != "Fabric" &&
    software != "Forge" &&
    software != "NeoForge" &&
    software != "Paper")
            {
                ShowError($"{software} server installation has not been added yet.");
                return;
            }

            if (VersionBox.SelectedItem is not string version)
            {
                ShowError("Please select a Minecraft version.");
                return;
            }

            string parent = LocationBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(parent))
            {
                ShowError("Please choose an installation location.");
                return;
            }

            int requiredJava;

            try
            {
                requiredJava = GetRequiredJavaMajor(version);
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
                return;
            }

            string serverFolder = Path.Combine(parent, name);
            string staging = serverFolder + ".installing-" + Guid.NewGuid().ToString("N");

            try
            {
                Directory.CreateDirectory(parent);

                if (Directory.Exists(serverFolder) || File.Exists(serverFolder))
                {
                    MessageBoxResult choice = MessageBox.Show(
                        $"A server named '{name}' already exists.\n\n" +
                        "If installation succeeds, its existing folder and ALL contents will be replaced. " +
                        "The old folder is kept if the new download fails.\n\nReplace it?",
                        "Server Already Exists",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (choice != MessageBoxResult.Yes)
                    {
                        CreationStatus.Text =
                            "Installation cancelled. Your existing server was not changed.";
                        CreationStatus.Foreground = Brushes.Orange;
                        return;
                    }
                }

                isInstalling = true;
                CreateServerButton.Content = "Installing Server...";
                CreateServerButton.IsEnabled = false;

                InstallationProgressPanel.Visibility = Visibility.Visible;
                InstallationProgressBar.IsIndeterminate = true;
                InstallationProgressBar.Value = 0;
                InstallationStepText.Text = "Checking Java runtime...";
                InstallationProgressText.Text = $"Checking for Java {requiredJava}...";
                CreationStatus.Text = "";

                bool javaReady = await EnsureJavaRuntimeAsync(requiredJava);

                if (!javaReady)
                    return;

                Directory.CreateDirectory(staging);

                string launchType = "Jar";
                string launchArguments = "";
                string? fabricLoaderVersion = null;
                string? forgeBuild = null;
                string? neoForgeBuild = null;

                Progress<DownloadProgress> progress = new(p =>
                {
                    if (p.TotalBytes is > 0)
                    {
                        double percent =
                            p.DownloadedBytes * 100.0 / p.TotalBytes.Value;

                        InstallationProgressBar.IsIndeterminate = false;
                        InstallationProgressBar.Value = Math.Min(100, percent);

                        InstallationProgressText.Text =
                            $"{percent:0.0}%  •  " +
                            $"{FormatBytes(p.DownloadedBytes)} / " +
                            $"{FormatBytes(p.TotalBytes.Value)}";
                    }
                    else
                    {
                        InstallationProgressBar.IsIndeterminate = true;

                        InstallationProgressText.Text =
                            $"{FormatBytes(p.DownloadedBytes)} downloaded";
                    }
                });

                if (software.Equals("Forge", StringComparison.OrdinalIgnoreCase))
                {
                    (launchType, launchArguments, forgeBuild) =
                        await InstallForgeAsync(
                            version,
                            staging,
                            requiredJava,
                            progress);
                }
                else if (software.Equals("NeoForge", StringComparison.OrdinalIgnoreCase))
                {
                    (launchType, launchArguments, neoForgeBuild) =
                        await InstallNeoForgeAsync(
                            version,
                            staging,
                            requiredJava,
                            progress);
                }
                else
                {
                    string downloadUrl;

                    if (software.Equals("Paper", StringComparison.OrdinalIgnoreCase))
                    {
                        InstallationStepText.Text =
                            "Getting the latest stable Paper build...";

                        downloadUrl = await GetPaperDownloadUrlAsync(version);

                        InstallationStepText.Text =
                            $"Downloading Paper server {version}...";
                    }
                    else if (software.Equals("Fabric", StringComparison.OrdinalIgnoreCase))
                    {
                        InstallationStepText.Text =
                            "Getting the latest stable Fabric Loader...";

                        (downloadUrl, fabricLoaderVersion) =
                            await GetFabricServerDownloadInfoAsync(version);

                        InstallationStepText.Text =
                            $"Downloading Fabric server {version} " +
                            $"(Loader {fabricLoaderVersion})...";
                    }
                    else
                    {
                        downloadUrl =
                            await GetVanillaServerDownloadUrlAsync(version);

                        InstallationStepText.Text =
                            $"Downloading Minecraft Java server {version}...";
                    }

                    InstallationProgressBar.IsIndeterminate = false;
                    InstallationProgressBar.Value = 0;

                    string partial = Path.Combine(staging, "server.jar.part");
                    string finalJar = Path.Combine(staging, "server.jar");

                    await DownloadFileWithProgressAsync(
                        downloadUrl,
                        partial,
                        progress);

                    File.Move(partial, finalJar);
                }

                InstallationStepText.Text = "Finishing server installation...";
                InstallationProgressBar.IsIndeterminate = false;
                InstallationProgressBar.Value = 100;
                InstallationProgressText.Text = "100%  •  Installation complete";


                string serverInfo =
                    "BlockHost Server Information\n\n" +
                    $"Name: {name}\n" +
                    $"Software: {software}\n" +
                    $"Minecraft Version: {version}\n" +
                    (fabricLoaderVersion == null
                        ? ""
                        : $"Fabric Loader Version: {fabricLoaderVersion}\n") +
                    (forgeBuild == null
                        ? ""
                        : $"Forge Version: {forgeBuild}\n") +
                    (neoForgeBuild == null
                        ? ""
                        : $"NeoForge Version: {neoForgeBuild}\n") +
                    $"Java Version: {requiredJava}\n" +
                    $"Launch Type: {launchType}\n" +
                    $"Launch Arguments: {launchArguments}\n" +
                    "Status: Installed\n";


                File.WriteAllText(
                    Path.Combine(staging, "server-info.txt"),
                    serverInfo);

                if (Directory.Exists(serverFolder))
                    Directory.Delete(serverFolder, true);
                else if (File.Exists(serverFolder))
                    File.Delete(serverFolder);

                Directory.Move(staging, serverFolder);

                LoadServers();

                InstallationStepText.Text =
                    $"{software} server installed successfully!";

                InstallationProgressText.Text =
                    $"Server installed in {serverFolder}";

                CreationStatus.Foreground = Brushes.LightGreen;
                CreationStatus.Text =
                    $"{software} {version} installed successfully!";

                string loaderDetails = "";

                if (fabricLoaderVersion != null)
                    loaderDetails = $"\nFabric Loader {fabricLoaderVersion} is installed.";

                if (forgeBuild != null)
                    loaderDetails = $"\nForge build {forgeBuild} is installed.";
                if (neoForgeBuild != null)
                    loaderDetails = $"\nNeoForge build {neoForgeBuild} is installed.";

                MessageBox.Show(
                    $"Your {software} {version} server is ready!" +
                    $"{loaderDetails}\n\n" +
                    $"Java {requiredJava} is ready.\n\n" +
                    $"{serverFolder}\n\n" +
                    "The server has been installed but has not been started yet.",
                    "BlockHost — Installation Complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                try
                {
                    if (Directory.Exists(staging))
                        Directory.Delete(staging, true);
                }
                catch { }

                InstallationStepText.Text = "Installation failed.";
                InstallationProgressText.Text = ex.Message;
                InstallationProgressBar.IsIndeterminate = false;
                InstallationProgressBar.Value = 0;

                ShowError($"Could not install the {software} server: " + ex.Message);
            }
            finally
            {
                isInstalling = false;
                CreateServerButton.Content = "Install Server";
                CreateServerButton.IsEnabled = true;
            }
        }


        private async Task<string> GetVanillaServerDownloadUrlAsync(string minecraftVersion)
        {
            using JsonDocument manifest = await GetJsonAsync(
                "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json");

            string? manifestUrl = null;
            foreach (JsonElement entry in manifest.RootElement.GetProperty("versions").EnumerateArray())
            {
                if (entry.GetProperty("id").GetString() == minecraftVersion)
                {
                    manifestUrl = entry.GetProperty("url").GetString();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(manifestUrl))
                throw new Exception($"Mojang's version manifest does not contain Minecraft {minecraftVersion}.");

            using JsonDocument versionDocument = await GetJsonAsync(manifestUrl);
            string? downloadUrl = versionDocument.RootElement.GetProperty("downloads")
                .GetProperty("server").GetProperty("url").GetString();

            if (string.IsNullOrWhiteSpace(downloadUrl))
                throw new Exception($"Mojang did not provide a server download for Minecraft {minecraftVersion}.");

            return downloadUrl;
        }


        private async Task<(string DownloadUrl, string LoaderVersion)> GetFabricServerDownloadInfoAsync(string minecraftVersion)
        {
            // Select the newest stable loader published by Fabric for this Minecraft version.
            using JsonDocument loaderDocument = await GetJsonAsync(
                $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(minecraftVersion)}");

            string? loaderVersion = null;
            foreach (JsonElement entry in loaderDocument.RootElement.EnumerateArray())
            {
                if (entry.TryGetProperty("loader", out JsonElement loader) &&
                    loader.TryGetProperty("stable", out JsonElement stable) && stable.GetBoolean() &&
                    loader.TryGetProperty("version", out JsonElement versionElement))
                {
                    loaderVersion = versionElement.GetString();
                    if (!string.IsNullOrWhiteSpace(loaderVersion))
                        break; // Fabric returns newest versions first.
                }
            }

            if (string.IsNullOrWhiteSpace(loaderVersion))
                throw new Exception($"Fabric does not currently provide a stable loader for Minecraft {minecraftVersion}.");

            // Fabric's executable server endpoint also requires a compatible installer version.
            using JsonDocument installerDocument = await GetJsonAsync("https://meta.fabricmc.net/v2/versions/installer");
            string? installerVersion = null;
            foreach (JsonElement entry in installerDocument.RootElement.EnumerateArray())
            {
                if (entry.TryGetProperty("stable", out JsonElement stable) && stable.GetBoolean() &&
                    entry.TryGetProperty("version", out JsonElement versionElement))
                {
                    installerVersion = versionElement.GetString();
                    if (!string.IsNullOrWhiteSpace(installerVersion))
                        break; // Fabric returns newest versions first.
                }
            }

            if (string.IsNullOrWhiteSpace(installerVersion))
                throw new Exception("Fabric did not return a stable installer version.");

            string url =
                $"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(minecraftVersion)}/{Uri.EscapeDataString(loaderVersion)}/{Uri.EscapeDataString(installerVersion)}/server/jar";
            return (url, loaderVersion);
        }

        private async Task DownloadFileWithProgressAsync(string url, string destinationPath,
            IProgress<DownloadProgress> progress)
        {
            using HttpResponseMessage response = await httpClient.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            long? total = response.Content.Headers.ContentLength;

            await using Stream input = await response.Content.ReadAsStreamAsync();
            await using FileStream output = new(destinationPath, FileMode.Create, FileAccess.Write,
                FileShare.None, 81920, useAsync: true);

            byte[] buffer = new byte[81920];
            long downloaded = 0;
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length))) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read));
                downloaded += read;
                progress.Report(new DownloadProgress(downloaded, total));
            }

            await output.FlushAsync();
            if (downloaded == 0)
                throw new Exception("The download was empty.");
            if (total.HasValue && downloaded != total.Value)
                throw new Exception("The download ended before all data was received.");
        }

        private static string FormatBytes(long bytes)
        {
            double mb = bytes / 1024.0 / 1024.0;
            return mb >= 1024 ? $"{mb / 1024.0:0.00} GB" : $"{mb:0.0} MB";
        }

        private sealed record DownloadProgress(long DownloadedBytes, long? TotalBytes);

        private void ShowError(string message)
        {
            CreationStatus.Foreground = new SolidColorBrush(Color.FromRgb(255, 110, 110));
            CreationStatus.Text = message;
        }

        private void RequestAutomaticPlayerCount(string folder, Process process)
        {
            try
            {
                automaticListRequests[folder] =
                    automaticListRequests.GetValueOrDefault(folder, 0) + 1;

                process.StandardInput.WriteLine("list");
            }
            catch
            {
                int pending = automaticListRequests.GetValueOrDefault(folder, 0);

                if (pending > 0)
                    automaticListRequests[folder] = pending - 1;
            }
        }
    }
}
