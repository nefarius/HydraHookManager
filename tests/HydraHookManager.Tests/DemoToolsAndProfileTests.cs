using System.IO.Compression;
using System.Text.Json;
using HydraHookManager.Models;
using HydraHookManager.Services;

namespace HydraHookManager.Tests;

public class DemoToolsAndProfileTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Archive_accepts_old_and_new_releases_without_extracting_unexpected_paths(bool includeLocksmith)
    {
        using MemoryStream data = CreateArchive(includeLocksmith);
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        string escaped = Path.Combine(directory.Parent!.FullName, $"{directory.Name}-outside.dll");
        try
        {
            using (ZipArchive archive = new(data, ZipArchiveMode.Update, leaveOpen: true))
            {
                archive.CreateEntry("../" + Path.GetFileName(escaped));
            }

            data.Position = 0;
            DemoToolsService.ExtractTools(data, directory.FullName, new FakeDllInspector(), _ => true);
            Assert.Equal(includeLocksmith, File.Exists(Path.Combine(directory.FullName, "HydraHook-Locksmith.dll")));
            Assert.Equal(includeLocksmith, File.Exists(Path.Combine(directory.FullName, "HydraHook-Audio.dll")));
            Assert.False(File.Exists(escaped));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Archive_rejects_a_failed_signature()
    {
        using MemoryStream data = CreateArchive(includeLocksmith: true);
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            Assert.Throws<InvalidDataException>(() =>
                DemoToolsService.ExtractTools(data, directory.FullName, new FakeDllInspector(), _ => false));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Shipped_Gothic_1_Remake_profile_matches_a_locksmith_export()
    {
        InjectionProfile profile = new()
        {
            Name = ProfilePolicy.LegacyGothicProfileName,
            Dlls = [new DllEntrySetting { Path = @"C:\Demos\HydraHook-Locksmith.dll", IsChecked = true }],
            Watch = new WatchConfig
            {
                Target = @"D:\Steam\Gothic\G1R\Binaries\Win64\G1R-Win64-Shipping.exe",
                Trigger = WatchTrigger.WaitForWindow
            }
        };

        Assert.True(PortableProfile.TryCreate(profile, out PortableProfile? exported, out string? error));
        Assert.Null(error);

        string path = Path.Combine(AppContext.BaseDirectory, "Profiles", PortableProfile.Gothic1RemakeFileName);
        PortableProfile shipped = PortableProfile.Read(path);
        PortableProfile expected = PortableProfile.CreateGothic1RemakeLocksmith();

        Assert.Equal(expected.Version, shipped.Version);
        Assert.Equal(expected.Name, shipped.Name);
        Assert.Equal(expected.Tools, shipped.Tools);
        Assert.Equal(expected.Watch!.Target, shipped.Watch!.Target);
        Assert.Equal(expected.Watch.Trigger, shipped.Watch.Trigger);
        Assert.Equal(expected.Watch.DelayMs, shipped.Watch.DelayMs);
        Assert.Equal(exported!.Name, shipped.Name);
        Assert.Equal(exported.Tools, shipped.Tools);
        Assert.Equal(exported.Watch!.Target, shipped.Watch.Target);
        Assert.Equal(exported.Watch.Trigger, shipped.Watch.Trigger);
        Assert.Equal(exported.Watch.DelayMs, shipped.Watch.DelayMs);
    }

    [Fact]
    public void Export_maps_demo_tools_and_strips_the_watch_path()
    {
        InjectionProfile profile = new()
        {
            Name = "FPS demo",
            Dlls =
            [
                new DllEntrySetting { Path = @"C:\Demos\HydraHook-FPS.dll", IsChecked = true },
                new DllEntrySetting { Path = @"C:\mods\custom.dll", IsChecked = false }
            ],
            Watch = new WatchConfig
            {
                Target = @"C:\Games\Game.exe",
                Trigger = WatchTrigger.WaitForDirect3D,
                DelayMs = 10
            }
        };

        Assert.True(PortableProfile.TryCreate(profile, out PortableProfile? portable, out string? error));
        Assert.Null(error);
        Assert.Equal(["fps"], portable!.Tools);
        Assert.Equal("Game.exe", portable.Watch!.Target);

        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "fps.hhprofile");
            PortableProfile.Write(path, portable);
            PortableProfile roundTrip = PortableProfile.Read(path);
            Assert.Equal("FPS demo", roundTrip.Name);
            Assert.Equal(["fps"], roundTrip.Tools);
            Assert.Equal("Game.exe", roundTrip.Watch!.Target);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Audio_profiles_round_trip_all_six_tools_and_reject_duplicates()
    {
        InjectionProfile profile = new()
        {
            Name = "All",
            Dlls = DemoToolsService.Tools.Values.Select(name => new DllEntrySetting { Path = name }).ToList()
        };
        Assert.True(PortableProfile.TryCreate(profile, out var portable, out _));
        Assert.Equal(2, portable!.Version);
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "all.hhprofile");
            PortableProfile.Write(path, portable);
            Assert.Equal(DemoToolsService.Tools.Keys, PortableProfile.Read(path).Tools);
            profile.Dlls.Add(profile.Dlls[0]);
            Assert.False(PortableProfile.TryCreate(profile, out _, out _));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void Rejects_unrelated_publisher_keys()
    {
        Assert.False(DemoToolsService.IsPublisherKey([1, 2, 3]));
    }

    [Fact]
    public void Export_rejects_custom_dlls()
    {
        InjectionProfile profile = new()
        {
            Name = "Custom",
            Dlls = [new DllEntrySetting { Path = @"C:\mods\custom.dll", IsChecked = true }]
        };

        Assert.False(PortableProfile.TryCreate(profile, out _, out string? error));
        Assert.Contains("official demo tools", error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"version":1,"name":"Demo","tools":["audio"]}""")]
    [InlineData("""{"version":2,"name":"Demo","tools":["fps"]}""")]
    [InlineData("""{"version":1,"name":"Demo","tools":["../../outside.dll"]}""")]
    [InlineData("""{"version":1,"name":"Demo","tools":["fps"],"watch":{"target":"c:/Game.exe"}}""")]
    [InlineData("""{"version":1,"name":"Demo","tools":["fps"],"rememberAutoLoad":true}""")]
    public void Portable_file_rejects_unknown_versions_external_files_and_automatic_actions(string json)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "test.hhprofile");
            File.WriteAllText(path, json);

            Exception? error = Record.Exception(() => PortableProfile.Read(path));

            Assert.True(error is InvalidDataException or JsonException);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static MemoryStream CreateArchive(bool includeLocksmith)
    {
        MemoryStream data = new();
        using (ZipArchive archive = new(data, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string name in DemoToolsService.Tools.Values.Append("HydraHook.dll").Append("Arial.spritefont"))
            {
                if (!includeLocksmith && name is "HydraHook-Locksmith.dll" or "HydraHook-Audio.dll")
                {
                    continue;
                }

                using Stream entry = archive.CreateEntry(name).Open();
                entry.WriteByte(1);
            }
        }

        data.Position = 0;
        return data;
    }
}
