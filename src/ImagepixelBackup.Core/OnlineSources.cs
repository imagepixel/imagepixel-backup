using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace ImagepixelBackup.Core;

/// <summary>Where to look for files that are only stored online before a folder is backed up.</summary>
/// <param name="Folders">The folders to look in. None if the backup cannot download anything.</param>
/// <param name="IsPerFile">
/// Whether the files found there are the very files restic reads, so that each one can be
/// freed up again as soon as it is saved. That holds for the folder of a cloud service. It
/// does not hold for a drive whose files a program makes out of files in a cloud folder, as
/// Cryptomator does for a vault: what restic reads cannot be told apart there, so whatever
/// was downloaded meanwhile is freed up again from time to time.
/// </param>
public sealed record OnlineSearch(IReadOnlyList<string> Folders, bool IsPerFile)
{
    public static readonly OnlineSearch None = new([], true);

    public bool IsNeeded => Folders.Count > 0;
}

/// <summary>A vault of Cryptomator that is open on this computer.</summary>
/// <param name="OpenAt">Where its files appear: a drive such as "D:\", or a folder.</param>
/// <param name="StorageFolder">The folder that holds its encrypted files.</param>
public sealed record OpenVault(string OpenAt, string StorageFolder);

/// <summary>
/// Tells where the files of a folder come from, as far as downloading them for a backup is
/// concerned. Only a cloud service that works through Windows (Files On-Demand: OneDrive,
/// iCloud Drive, Dropbox and others) keeps files on the computer that are only stored
/// online. Every other place, such as a disk, a network drive or the drive of a program
/// with a cache of its own, is not searched at all: looking through a drive of that kind
/// can make Windows wait for it without end.
/// </summary>
public sealed class OnlineSources
{
    /// <summary>The folders cloud services keep in sync through Windows. Replaceable for tests.</summary>
    public Func<IReadOnlyList<string>> SyncRoots { get; init; } = () => [];

    /// <summary>The vault of Cryptomator a folder lies in, if any. Replaceable for tests.</summary>
    public Func<string, OpenVault?> VaultContaining { get; init; } = _ => null;

    /// <summary>What this computer has. Nothing outside Windows: files that are only stored online are handled there only.</summary>
    public static OnlineSources ForThisComputer() =>
        OperatingSystem.IsWindows()
            ? new OnlineSources { SyncRoots = WindowsSyncRoots.OfCurrentUser, VaultContaining = CryptomatorVaults.Containing }
            : new OnlineSources();

    public OnlineSearch For(string folder)
    {
        var roots = SyncRoots();

        // a folder of a cloud service, or a folder inside one
        if (roots.Any(root => FolderRules.Contains(root, folder)))
        {
            return new OnlineSearch([folder], IsPerFile: true);
        }

        // a folder around one, such as the profile folder around OneDrive
        var inside = roots.Where(root => FolderRules.Contains(folder, root)).ToList();
        if (inside.Count > 0)
        {
            return new OnlineSearch(inside, IsPerFile: true);
        }

        // a vault whose encrypted files lie in a cloud folder
        if (CloudVault(folder, roots) is { } vault)
        {
            return new OnlineSearch([vault.StorageFolder], IsPerFile: false);
        }

        return OnlineSearch.None;
    }

    /// <summary>
    /// The vault a folder lies in, if its encrypted files lie in a folder of a cloud service.
    /// A backup through the vault then downloads every one of them each time, because the
    /// program behind it reads every file restic looks at; a backup of the folder with the
    /// encrypted files downloads only what changed.
    /// </summary>
    public OpenVault? CloudVault(string folder) => CloudVault(folder, SyncRoots());

    private OpenVault? CloudVault(string folder, IReadOnlyList<string> roots) =>
        VaultContaining(folder) is { } vault && roots.Any(root => FolderRules.Contains(root, vault.StorageFolder))
            ? vault
            : null;
}

/// <summary>The folders cloud services have registered with Windows for Files On-Demand.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsSyncRoots
{
    private const string ManagerKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager";

    public static IReadOnlyList<string> OfCurrentUser()
    {
        var found = new List<string>();
        try
        {
            var user = WindowsIdentity.GetCurrent().User?.Value;
            using var manager = Registry.LocalMachine.OpenSubKey(ManagerKey);
            if (user is null || manager is null)
            {
                return found;
            }

            // one key per service and account, with the folder of each user who uses it
            foreach (var name in manager.GetSubKeyNames())
            {
                using var roots = manager.OpenSubKey(name + @"\UserSyncRoots");
                if (roots?.GetValue(user) is string { Length: > 0 } path && !found.Contains(path, FolderRules.PathComparer))
                {
                    found.Add(path);
                }
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // without the list nothing is searched; the backup itself still works
        }

        return found;
    }
}

/// <summary>
/// Reads which vaults Cryptomator knows and where they are open. Cryptomator keeps them in
/// its settings file; a vault shown as a drive carries its name as the label of the drive.
/// </summary>
public static class CryptomatorVaults
{
    /// <summary>The name Cryptomator gives the file system of an open vault on Windows.</summary>
    public const string FileSystemName = "cryptoFs";

    private sealed record Known(string StorageFolder, string? Name, string? MountPoint);

    /// <summary>The open vault the folder lies in, if any.</summary>
    [SupportedOSPlatform("windows")]
    public static OpenVault? Containing(string folder)
    {
        var settings = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cryptomator", "settings.json");
        string json;
        try
        {
            if (!File.Exists(settings))
            {
                return null;
            }

            json = File.ReadAllText(settings);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        string? fileSystem = null;
        string? label = null;
        var drive = Path.GetPathRoot(Path.GetFullPath(folder));
        try
        {
            if (!string.IsNullOrEmpty(drive) && new DriveInfo(drive) is { IsReady: true } info)
            {
                fileSystem = info.DriveFormat;
                label = info.VolumeLabel;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // then only a vault opened at a set place can be recognised
        }

        return Find(folder, json, fileSystem, label);
    }

    /// <summary>
    /// Finds the vault a folder lies in from the settings of Cryptomator and the drive the
    /// folder is on. A vault opened at a place set in its settings is recognised by that
    /// place, one opened on a drive letter Cryptomator chose by the name of the drive.
    /// </summary>
    public static OpenVault? Find(string folder, string settingsJson, string? fileSystem, string? driveLabel)
    {
        var vaults = Read(settingsJson);

        foreach (var vault in vaults)
        {
            if (vault.MountPoint is { Length: > 0 } place && FolderRules.Contains(place, folder))
            {
                return new OpenVault(Path.GetFullPath(place), vault.StorageFolder);
            }
        }

        if (!string.Equals(fileSystem, FileSystemName, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(driveLabel))
        {
            return null;
        }

        // two vaults of the same name cannot be told apart by it
        var named = vaults.Where(vault => string.Equals(vault.Name, driveLabel, StringComparison.Ordinal)).ToList();
        return named.Count == 1 && Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } drive
            ? new OpenVault(drive, named[0].StorageFolder)
            : null;
    }

    private static List<Known> Read(string json)
    {
        var vaults = new List<Known>();
        try
        {
            using var settings = JsonDocument.Parse(json);
            if (!settings.RootElement.TryGetProperty("directories", out var directories) || directories.ValueKind != JsonValueKind.Array)
            {
                return vaults;
            }

            foreach (var directory in directories.EnumerateArray())
            {
                if (Text(directory, "path") is { } path)
                {
                    vaults.Add(new Known(path, Text(directory, "displayName"), Text(directory, "mountPoint")));
                }
            }
        }
        catch (JsonException)
        {
            // a settings file that cannot be read names no vault
        }

        return vaults;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;
}
