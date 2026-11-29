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

    [Theory]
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
                if (!includeLocksmith && name == "HydraHook-Locksmith.dll")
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
