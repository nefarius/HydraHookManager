using System.Text;
using System.Windows;
using HydraHookManager.Models;
using HydraHookManager.Services;

namespace HydraHookManager.Tests;

public sealed class JsonSettingsServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hhm-settings-" + Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_directory, "nested", "settings.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Missing_file_yields_defaults()
    {
        JsonSettingsService service = new(SettingsPath);

        Assert.Empty(service.Current.DllPaths);
        Assert.Equal("Name", service.Current.SortKey);
        Assert.True(service.Current.IsUpdateCheckEnabled);
        Assert.True(service.Current.IsTreeView);
        Assert.True(service.Current.IsAutoRefreshEnabled);
        Assert.False(service.Current.ShowWindowedOnly);
        Assert.False(service.Current.ShowDirect3DOnly);
        Assert.False(service.Current.ShowInjectedOnly);
    }

    [Fact]
    public void Null_dll_list_is_normalized_to_empty()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, "{\"DllPaths\":null,\"SortKey\":\"Pid\"}");

        JsonSettingsService service = new(SettingsPath);

        Assert.NotNull(service.Current.DllPaths);
        Assert.Empty(service.Current.DllPaths);
        Assert.Equal("Pid", service.Current.SortKey);
    }

    [Fact]
    public void Corrupt_file_yields_defaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, "{ not json");

        JsonSettingsService service = new(SettingsPath);

        Assert.Empty(service.Current.DllPaths);
    }

    [Fact]
    public void Save_creates_the_directory_and_round_trips_every_field()
    {
        JsonSettingsService writer = new(SettingsPath);
        writer.Current.DllPaths = [@"C:\a.dll", @"C:\b.dll"];
        writer.Current.SortKey = "Id";
        writer.Current.SortDescending = true;
        writer.Current.WindowLeft = 11;
        writer.Current.WindowTop = 22;
        writer.Current.WindowWidth = 800;
        writer.Current.WindowHeight = 600;
        writer.Current.WindowState = WindowState.Maximized;
        writer.Current.IsUpdateCheckEnabled = false;
        writer.Current.LastUpdateCheckDate = new DateOnly(2026, 11, 23);
        writer.Current.IsTreeView = false;
        writer.Current.IsAutoRefreshEnabled = false;
        writer.Current.ShowWindowedOnly = true;
        writer.Current.ShowDirect3DOnly = true;
        writer.Current.ShowInjectedOnly = true;

        writer.Save();
        AppSettings loaded = new JsonSettingsService(SettingsPath).Current;

        Assert.Equal([@"C:\a.dll", @"C:\b.dll"], loaded.DllPaths);
        Assert.NotNull(loaded.Dlls);
        Assert.Equal([@"C:\a.dll", @"C:\b.dll"], loaded.Dlls.Select(entry => entry.Path));
        Assert.All(loaded.Dlls, entry => Assert.True(entry.IsChecked));
        Assert.Equal("Id", loaded.SortKey);
        Assert.True(loaded.SortDescending);
        Assert.Equal(11, loaded.WindowLeft);
        Assert.Equal(22, loaded.WindowTop);
        Assert.Equal(800, loaded.WindowWidth);
        Assert.Equal(600, loaded.WindowHeight);
        Assert.Equal(WindowState.Maximized, loaded.WindowState);
        Assert.False(loaded.IsUpdateCheckEnabled);
        Assert.Equal(new DateOnly(2026, 11, 23), loaded.LastUpdateCheckDate);
        Assert.False(loaded.IsTreeView);
        Assert.False(loaded.IsAutoRefreshEnabled);
        Assert.True(loaded.ShowWindowedOnly);
        Assert.True(loaded.ShowDirect3DOnly);
        Assert.True(loaded.ShowInjectedOnly);
    }

    [Fact]
    public void Legacy_dll_paths_migrate_to_checked_entries_and_null_entries_are_dropped()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{"DllPaths":["C:\\legacy.dll"," "],"Dlls":null}""");

        AppSettings migrated = new JsonSettingsService(SettingsPath).Current;

        Assert.Equal(["C:\\legacy.dll"], migrated.DllPaths);
        Assert.True(migrated.Dlls!.Single().IsChecked);

        File.WriteAllText(SettingsPath, """{"Dlls":[null,{"Path":"C:\\keep.dll","IsChecked":false}],"DllPaths":["C:\\stale.dll"],"DllPaneHeight":12}""");
        AppSettings explicitEntries = new JsonSettingsService(SettingsPath).Current;

        Assert.Equal(["C:\\keep.dll"], explicitEntries.DllPaths);
        Assert.False(explicitEntries.Dlls!.Single().IsChecked);
        Assert.Equal(12, explicitEntries.DllPaneHeight);
    }

    [Fact]
    public void Profiles_round_trip_and_drop_blank_duplicate_and_missing_names()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """
            {
              "Profiles": [
                null,
                {"Name":"  ","Dlls":[{"Path":"C:\\nope.dll","IsChecked":true}]},
                {"Name":"  Alpha ","Dlls":[null,{"Path":"C:\\a.dll","IsChecked":false},{"Path":" ","IsChecked":true}],"Watch":{"Target":"  game.exe  ","Trigger":"OnLaunch","DelayMs":999999}},
                {"Name":"alpha","Dlls":[{"Path":"C:\\other.dll","IsChecked":true}]}
              ],
              "ActiveProfileName":"ALPHA"
            }
            """);

        AppSettings loaded = new JsonSettingsService(SettingsPath).Current;

        InjectionProfile profile = Assert.Single(loaded.Profiles);
        Assert.Equal("Alpha", profile.Name);
        Assert.Equal("Alpha", loaded.ActiveProfileName);
        Assert.Equal(@"C:\a.dll", Assert.Single(profile.Dlls).Path);
        Assert.False(profile.Dlls[0].IsChecked);
        Assert.Equal("game.exe", profile.Watch!.Target);
        Assert.Equal(WatchTrigger.OnLaunch, profile.Watch.Trigger);
        Assert.Equal(30_000, profile.Watch.DelayMs);

        loaded.Profiles.Add(new InjectionProfile
        {
            Name = "Beta",
            Dlls = [new DllEntrySetting { Path = @"C:\b.dll", IsChecked = true }],
            Watch = new WatchConfig { Target = @"C:\b.exe", Trigger = WatchTrigger.WaitForDirect3D, DelayMs = 10 }
        });
        JsonSettingsService writer = new(SettingsPath);
        writer.Current.Profiles = loaded.Profiles;
        writer.Current.ActiveProfileName = "Beta";
        writer.Save();

        AppSettings roundTrip = new JsonSettingsService(SettingsPath).Current;
        Assert.Equal("Beta", roundTrip.ActiveProfileName);
        Assert.Equal(WatchTrigger.WaitForDirect3D, roundTrip.Profiles.Single(item => item.Name == "Beta").Watch!.Trigger);
        Assert.DoesNotContain("IsWatchArmed", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"FutureTrigger\"")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void An_unknown_watch_trigger_falls_back_without_discarding_the_file(string triggerJson)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        string json = """
            {
              "DllPaths":["C:\\kept.dll"],
              "Profiles":[{"Name":"Alpha","Dlls":[{"Path":"C:\\a.dll","IsChecked":true}],"Watch":{"Target":"game.exe","Trigger":__TRIGGER__,"DelayMs":5}}],
              "ActiveProfileName":"Alpha"
            }
            """.Replace("__TRIGGER__", triggerJson, StringComparison.Ordinal);
        File.WriteAllText(SettingsPath, json);

        AppSettings loaded = new JsonSettingsService(SettingsPath).Current;

        Assert.Equal([@"C:\kept.dll"], loaded.DllPaths);
        Assert.Equal("Alpha", loaded.ActiveProfileName);
        Assert.Equal(WatchTrigger.WaitForWindow, Assert.Single(loaded.Profiles).Watch!.Trigger);
        Assert.Equal("game.exe", loaded.Profiles[0].Watch!.Target);
    }

    [Fact]
    public void Legacy_gothic_settings_become_a_normal_profile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """
            {
              "Profiles": [{"Name":"Demo tools","Dlls":[]}],
              "Gothic": {
                "ExecutablePath": "D:\\Steam\\Gothic\\G1R\\Binaries\\Win64\\G1R-Win64-Shipping.exe",
                "LocksmithPath": "C:\\Tools\\HydraHook-Locksmith.dll",
                "RememberAutoLoad": true
              }
            }
            """);

        AppSettings loaded = new JsonSettingsService(SettingsPath).Current;

        InjectionProfile gothic = Assert.Single(loaded.Profiles, profile => profile.Name.StartsWith("Gothic", StringComparison.Ordinal));
        Assert.Equal(@"D:\Steam\Gothic\G1R\Binaries\Win64\G1R-Win64-Shipping.exe", gothic.Watch!.Target);
        Assert.Equal(@"C:\Tools\HydraHook-Locksmith.dll", Assert.Single(gothic.Dlls).Path);
        Assert.False(gothic.RememberAutoLoad);
        Assert.False(loaded.Profiles.Single(profile => profile.Name == "Demo tools").RememberAutoLoad);

        JsonSettingsService writer = new(SettingsPath);
        writer.Current.Profiles = loaded.Profiles;
        writer.Current.ActiveProfileName = loaded.ActiveProfileName;
        writer.Save();
        Assert.DoesNotContain("\"Gothic\"", File.ReadAllText(SettingsPath), StringComparison.Ordinal);
    }

    [Fact]
    public void A_utf8_bom_is_stripped_so_existing_settings_still_load()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        byte[] json = Encoding.UTF8.GetBytes("""{"DllPaths":["C:\\kept.dll"]}""");
        File.WriteAllBytes(SettingsPath, [0xEF, 0xBB, 0xBF, .. json]);

        AppSettings loaded = new JsonSettingsService(SettingsPath).Current;

        Assert.Equal([@"C:\kept.dll"], loaded.DllPaths);
    }

    [Fact]
    public void A_json_null_file_yields_defaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, "null");

        AppSettings loaded = new JsonSettingsService(SettingsPath).Current;

        Assert.Empty(loaded.DllPaths);
        Assert.Empty(loaded.Profiles);
    }

    [Fact]
    public void An_unknown_active_profile_name_is_cleared()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{"Profiles":[{"Name":"Alpha","Dlls":[]}],"ActiveProfileName":"missing"}""");

        AppSettings loaded = new JsonSettingsService(SettingsPath).Current;

        Assert.Equal("Alpha", Assert.Single(loaded.Profiles).Name);
        Assert.Null(loaded.ActiveProfileName);
    }

    [Fact]
    public void Save_leaves_no_temporary_file_behind()
    {
        JsonSettingsService service = new(SettingsPath);

        service.Save();

        Assert.True(File.Exists(SettingsPath));
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public void Concurrent_revocation_blocks_a_stale_update_and_later_saves()
    {
        JsonSettingsService first = new(SettingsPath);
        first.Current.Profiles.Add(new InjectionProfile { Name = "G1", FollowSignedDemos = true });
        Assert.True(first.Save());
        JsonSettingsService stale = new(SettingsPath);
        Assert.True(stale.Current.Profiles.Single().FollowSignedDemos);
        first.Current.Profiles.Single().FollowSignedDemos = false;
        Assert.True(first.Save());
        bool applied = false;
        Assert.False(stale.Save(() => applied = true));
        Assert.False(applied);
        Assert.False(stale.Save());
        Assert.False(new JsonSettingsService(SettingsPath).Current.Profiles.Single().FollowSignedDemos);
    }

    [Fact]
    public void Legacy_writer_during_commit_keeps_its_settings_and_its_staging_file()
    {
        JsonSettingsService service = new(SettingsPath);
        Assert.True(service.Save());
        Assert.False(service.Save(() =>
        {
            File.WriteAllText(SettingsPath, "{}");
            File.WriteAllText(SettingsPath + ".tmp", "legacy");
        }));

        Assert.Equal("{}", File.ReadAllText(SettingsPath));
        Assert.Equal("legacy", File.ReadAllText(SettingsPath + ".tmp"));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, "*.tmp"));
    }

    private JsonSettingsService SaveRemembered()
    {
        JsonSettingsService service = new(SettingsPath);
        service.Current.Profiles.Add(new InjectionProfile
        {
            Name = "G1",
            Watch = new WatchConfig { Target = "game.exe" },
            Dlls = [new() { Path = @"C:\Tools\demo.dll", IsChecked = true }],
            RememberAutoLoad = true
        });
        Assert.True(service.Save());
        return service;
    }

    [Fact]
    public void Restore_accepts_unrelated_preferences_and_excludes_writers_through_queue()
    {
        var service = SaveRemembered();
        var other = new JsonSettingsService(SettingsPath);
        other.Current.LastUpdateCheckDate = new DateOnly(2026, 12, 19);
        Assert.True(other.Save());
        var expected = service.Current.Profiles.Single();
        other.Current.Profiles.Single().RememberAutoLoad = false;
        bool queued = false;
        Assert.True(service.TryQueueRemembered(expected, () =>
        {
            Assert.False(other.Save());
            queued = true;
        }));
        Assert.True(queued);
        Assert.True(other.Save());
        Assert.False(service.TryQueueRemembered(expected, () => Assert.Fail("Revoked watch queued")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Revocation_survives_rename_and_signed_adoption(bool follow)
    {
        var service = SaveRemembered();
        var original = service.Current.Profiles.Single();
        original.FollowSignedDemos = true;
        original.Dlls.Single().Path = @"C:\Old\HydraHook-FPS.dll";
        Assert.True(service.Save());

        var other = new JsonSettingsService(SettingsPath);
        var profile = other.Current.Profiles.Single();
        profile.Name = "Renamed";
        other.Current.CachedDemoDirectory = @"C:\New";
        other.Current.CachedDemoFiles = ["HydraHook-FPS.dll"];
        profile.Dlls.Single().Path = @"C:\New\HydraHook-FPS.dll";
        Assert.True(other.Save());
        Assert.False(service.TryQueueRemembered(original, () => Assert.Fail("Unexpected path change")));
        Assert.True(service.RevokeConsent("G1", follow));
        var saved = new JsonSettingsService(SettingsPath).Current.Profiles.Single();
        Assert.Equal("Renamed", saved.Name);
        Assert.Equal(follow, saved.RememberAutoLoad);
        Assert.Equal(!follow, saved.FollowSignedDemos);
        Assert.Equal(@"C:\New\HydraHook-FPS.dll", saved.Dlls.Single().Path);
    }

    [Fact]
    public void Legacy_profile_keeps_identity_after_first_save_and_rename()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """
            {"Profiles":[{"Name":"G1","RememberAutoLoad":true,"Watch":{"Target":"game.exe"},
              "Dlls":[{"Path":"demo.dll","IsChecked":true}]}]}
            """);
        var first = new JsonSettingsService(SettingsPath);
        Assert.True(first.Current.Profiles.Single().RememberAutoLoad);
        var second = new JsonSettingsService(SettingsPath);
        second.Current.Profiles.Single().Name = "Renamed";
        Assert.True(second.Save());
        Assert.True(first.RevokeConsent("G1"));
        Assert.False(new JsonSettingsService(SettingsPath).Current.Profiles.Single().RememberAutoLoad);
    }

    [Fact]
    public void Same_name_replacement_with_identical_paths_has_independent_consent()
    {
        var service = SaveRemembered();
        var other = new JsonSettingsService(SettingsPath);
        var old = other.Current.Profiles.Single();
        other.Current.Profiles = [new InjectionProfile
        {
            Name = old.Name, Watch = old.Watch, Dlls = old.Dlls, RememberAutoLoad = true
        }];
        Assert.True(other.Save());
        Assert.False(service.RevokeConsent("G1"));
        Assert.True(new JsonSettingsService(SettingsPath).Current.Profiles.Single().RememberAutoLoad);
    }

    [Fact]
    public void Follow_opt_out_does_not_cancel_unchanged_remembered_watch()
    {
        var service = SaveRemembered();
        var profile = service.Current.Profiles.Single();
        profile.FollowSignedDemos = true;
        Assert.True(service.Save());
        var other = new JsonSettingsService(SettingsPath);
        other.Current.Profiles.Single().FollowSignedDemos = false;
        Assert.True(other.Save());
        bool queued = false;
        Assert.True(service.TryQueueRemembered(profile, () => queued = true));
        Assert.True(queued);
    }

    [Fact]
    public void Stale_stop_revokes_only_the_remembered_profile()
    {
        var service = SaveRemembered();
        var other = new JsonSettingsService(SettingsPath);
        other.Current.SortKey = "Pid";
        Assert.True(other.Save());
        Assert.False(service.Save());
        Assert.True(service.RevokeConsent("G1"));
        Assert.False(service.Save());
        var saved = new JsonSettingsService(SettingsPath).Current;
        Assert.Equal("Pid", saved.SortKey);
        Assert.False(saved.Profiles.Single().RememberAutoLoad);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stale_revoke_rejects_replaced_target_or_dll_under_same_name(bool replaceTarget)
    {
        var service = SaveRemembered();
        var other = new JsonSettingsService(SettingsPath);
        var replacement = other.Current.Profiles.Single();
        if (replaceTarget)
            replacement.Watch!.Target = "other.exe";
        else
            replacement.Dlls.Single().Path = @"C:\Tools\other.dll";
        Assert.True(other.Save());
        Assert.False(service.RevokeConsent("G1"));
        Assert.True(new JsonSettingsService(SettingsPath).Current.Profiles.Single().RememberAutoLoad);
    }

    [Fact]
    public void Revoking_updates_preserves_remembered_watch_and_concurrent_preferences()
    {
        var service = SaveRemembered();
        service.Current.Profiles.Single().FollowSignedDemos = true;
        Assert.True(service.Save());
        var other = new JsonSettingsService(SettingsPath);
        other.Current.SortKey = "Pid";
        Assert.True(other.Save());
        Assert.True(service.RevokeConsent("G1", followDemos: true));
        var saved = new JsonSettingsService(SettingsPath).Current;
        Assert.Equal("Pid", saved.SortKey);
        Assert.True(saved.Profiles.Single().RememberAutoLoad);
        Assert.False(saved.Profiles.Single().FollowSignedDemos);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Legacy_staging_cannot_be_created_or_moved_during_final_replace(bool existing)
    {
        var service = SaveRemembered();
        string legacy = SettingsPath + ".tmp";
        if (existing)
            File.WriteAllText(legacy, "legacy");

        using (service.GuardLegacyStaging())
        {
            Assert.ThrowsAny<IOException>(() => { using var writer = File.Create(legacy); });
            Assert.ThrowsAny<IOException>(() => File.Move(legacy, SettingsPath, overwrite: true));
        }

        Assert.True(new JsonSettingsService(SettingsPath).Current.Profiles.Single().RememberAutoLoad);
        if (existing)
            Assert.Equal("legacy", File.ReadAllText(legacy));
        else
            Assert.False(File.Exists(legacy));
    }

    [Fact]
    public void Save_overwrites_an_existing_file()
    {
        JsonSettingsService service = new(SettingsPath);
        service.Save();
        service.Current.SortKey = "WindowTitle";

        service.Save();

        Assert.Equal("WindowTitle", new JsonSettingsService(SettingsPath).Current.SortKey);
    }

    [Fact]
    public void Save_never_throws_when_the_target_is_not_writable()
    {
        Directory.CreateDirectory(SettingsPath);
        JsonSettingsService service = new(SettingsPath);

        bool saved = true;
        Exception? thrown = Record.Exception(() => saved = service.Save());

        Assert.Null(thrown);
        Assert.False(saved);
    }
}
