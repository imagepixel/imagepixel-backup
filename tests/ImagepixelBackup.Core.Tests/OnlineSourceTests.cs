using System.Text.Json;

namespace ImagepixelBackup.Core.Tests;

public sealed class OnlineSourceTests
{
    private static readonly string Home = Path.Combine(Path.GetTempPath(), "ipb-sources", "anna");
    private static readonly string OneDrive = Path.Combine(Home, "OneDrive");

    private static OnlineSources With(OpenVault? vault = null) => new()
    {
        SyncRoots = () => [OneDrive],
        VaultContaining = _ => vault,
    };

    [Fact]
    public void A_folder_inside_a_cloud_folder_is_searched_itself()
    {
        var folder = Path.Combine(OneDrive, "Bilder");

        var search = With().For(folder);

        Assert.Equal([folder], search.Folders);
        Assert.True(search.IsPerFile);
    }

    [Fact]
    public void Around_a_cloud_folder_only_the_cloud_folder_is_searched()
    {
        var search = With().For(Home);

        Assert.Equal([OneDrive], search.Folders);
        Assert.True(search.IsPerFile);
    }

    [Fact]
    public void A_folder_that_only_begins_like_a_cloud_folder_is_not_one()
    {
        var search = With().For(OneDrive + " alt");

        Assert.False(search.IsNeeded);
    }

    [Fact]
    public void An_ordinary_folder_or_drive_is_not_searched()
    {
        Assert.False(With().For(Path.Combine(Home, "Dokumente")).IsNeeded);
        Assert.Same(OnlineSearch.None, new OnlineSources().For(Home));
    }

    [Fact]
    public void A_vault_whose_files_lie_in_a_cloud_folder_is_swept_there()
    {
        var storage = Path.Combine(OneDrive, "Daten", "Tresor");
        var drive = Path.Combine(Path.GetTempPath(), "ipb-sources", "Laufwerk");

        var search = With(new OpenVault(drive, storage)).For(Path.Combine(drive, "Fotos"));

        Assert.Equal([storage], search.Folders);
        Assert.False(search.IsPerFile);
    }

    [Fact]
    public void A_vault_on_a_disk_needs_nothing()
    {
        var storage = Path.Combine(Home, "Tresore", "Privat");
        var drive = Path.Combine(Path.GetTempPath(), "ipb-sources", "Laufwerk");

        Assert.False(With(new OpenVault(drive, storage)).For(drive).IsNeeded);
    }

    private static string Settings(params (string Path, string Name, string MountPoint)[] vaults) =>
        JsonSerializer.Serialize(new
        {
            directories = vaults.Select(vault => new { path = vault.Path, displayName = vault.Name, mountPoint = vault.MountPoint, port = 42427 }),
            mountService = "",
        });

    [SkippableFact]
    public void A_vault_on_a_drive_letter_is_known_by_the_name_of_the_drive()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drive letters exist on Windows");
        var settings = Settings((@"C:\Users\anna\OneDrive\Tresor", "Tresor", ""), (@"E:\Archiv", "Archiv", ""));

        var vault = CryptomatorVaults.Find(@"D:\Fotos", settings, "cryptoFs", "Tresor");

        Assert.Equal(new OpenVault(@"D:\", @"C:\Users\anna\OneDrive\Tresor"), vault);
    }

    [SkippableFact]
    public void A_disk_that_only_has_the_name_of_a_vault_is_not_taken_for_it()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drive letters exist on Windows");
        var settings = Settings((@"C:\Users\anna\OneDrive\Tresor", "Tresor", ""));

        Assert.Null(CryptomatorVaults.Find(@"E:\", settings, "NTFS", "Tresor"));
        Assert.Null(CryptomatorVaults.Find(@"E:\", settings, "cryptoFs", "Anderer"));
    }

    [SkippableFact]
    public void Two_vaults_of_the_same_name_cannot_be_told_apart()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drive letters exist on Windows");
        var settings = Settings((@"C:\Tresor", "Tresor", ""), (@"C:\Users\anna\OneDrive\Tresor", "Tresor", ""));

        Assert.Null(CryptomatorVaults.Find(@"D:\", settings, "cryptoFs", "Tresor"));
    }

    [Fact]
    public void A_vault_opened_at_a_set_place_is_known_by_that_place()
    {
        var place = Path.Combine(Path.GetTempPath(), "ipb-sources", "Tresor offen");
        var storage = Path.Combine(OneDrive, "Tresor");
        var settings = Settings((storage, "Tresor", place));

        var vault = CryptomatorVaults.Find(Path.Combine(place, "Fotos"), settings, fileSystem: null, driveLabel: null);

        Assert.Equal(new OpenVault(place, storage), vault);
        Assert.Null(CryptomatorVaults.Find(Path.Combine(Home, "Fotos"), settings, null, null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("kein JSON")]
    [InlineData("{\"directories\": 5}")]
    [InlineData("{\"directories\": [ {\"displayName\": \"ohne Pfad\"}, 7 ]}")]
    public void Settings_that_cannot_be_read_name_no_vault(string settings)
    {
        Assert.Null(CryptomatorVaults.Find(Path.Combine(Home, "Fotos"), settings, "cryptoFs", "Tresor"));
    }

    [SkippableFact]
    public void The_root_of_a_drive_contains_its_folders()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "drive letters exist on Windows");

        Assert.True(FolderRules.Contains(@"D:\", @"D:\Fotos"));
        Assert.True(FolderRules.Contains(@"D:\", @"D:\"));
        Assert.False(FolderRules.Contains(@"D:\Fotos", @"D:\"));
        Assert.True(FolderRules.Overlap(@"D:\", @"D:\Backup"));
    }
}
