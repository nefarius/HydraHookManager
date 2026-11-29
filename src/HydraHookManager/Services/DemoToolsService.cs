using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HydraHookManager.Models;

namespace HydraHookManager.Services;

public sealed class DemoToolsService(IHttpClientFactory clientFactory, IDllInspectorService inspector)
{
    public const string ClientName = "HydraHookDemoTools";
    private const int MaxBytes = 64 * 1024 * 1024;
    private const string DownloadUrl = "https://github.com/nefarius/HydraHook/releases/latest/download/HydraHook-x64.zip";

    internal static IReadOnlyDictionary<string, string> Tools { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["imgui"] = "HydraHook-ImGui.dll",
        ["fps"] = "HydraHook-FPS.dll",
        ["directxtk"] = "HydraHook-DirectXTK.dll",
        ["opencv"] = "HydraHook-OpenCV.dll",
        ["locksmith"] = "HydraHook-Locksmith.dll"
    };

    public async Task<string> DownloadAsync(CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using HttpClient client = clientFactory.CreateClient(ClientName);
        client.MaxResponseContentBufferSize = MaxBytes;
        using HttpResponseMessage response = await client.GetAsync(DownloadUrl, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("The release download must use HTTPS.");
        }

        byte[] bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        string staging = Path.Combine(AppPaths.DataDirectory, "DemoTools", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using MemoryStream archive = new(bytes, writable: false);
            ExtractTools(archive, staging, inspector, HasValidSignature, timeout.Token);
            // Each install has its own path so an update cannot replace a loaded DLL.
            return staging;
        }
        catch
        {
            Directory.Delete(staging, recursive: true);
            throw;
        }
    }

    internal static void ExtractTools(Stream source, string directory, IDllInspectorService inspector,
        Func<string, bool> verifySignature, CancellationToken cancellationToken = default)
    {
        using ZipArchive archive = new(source, ZipArchiveMode.Read, leaveOpen: true);
        HashSet<string> expected = new(Tools.Values, StringComparer.OrdinalIgnoreCase) { "HydraHook.dll", "Arial.spritefont" };
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!expected.TryGetValue(entry.FullName, out string? name))
            {
                continue;
            }

            if (!seen.Add(name) || entry.Length > MaxBytes - total)
            {
                throw new InvalidDataException("Duplicate or oversized files in the HydraHook release.");
            }

            total += entry.Length;
            string path = Path.Combine(directory, name);
            using (Stream input = entry.Open())
            using (FileStream output = File.Open(path, FileMode.CreateNew))
            {
                byte[] buffer = new byte[64 * 1024];
                long remaining = entry.Length;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (count == 0)
                    {
                        throw new InvalidDataException($"Truncated release file {name}.");
                    }

                    output.Write(buffer, 0, count);
                    remaining -= count;
                }

                if (input.ReadByte() != -1)
                {
                    throw new InvalidDataException($"Release file {name} exceeds its declared length.");
                }
            }
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && (inspector.Inspect(path) is not { Status: DllFileStatus.Ok, Architecture: DllArchitecture.X64 }
                    || !verifySignature(path)))
            {
                throw new InvalidDataException($"{name} is not a valid signed x64 DLL.");
            }
        }

        if (expected.Any(name => name != Tools["locksmith"] && !seen.Contains(name)))
        {
            throw new InvalidDataException("The HydraHook release is missing required demo tools.");
        }
    }

    private static unsafe bool HasValidSignature(string path)
    {
        // WINTRUST_ACTION_GENERIC_VERIFY_V2 checks the embedded Authenticode signature without displaying UI.
        Guid policy = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        fixed (char* filePath = path)
        {
            TrustFile file = new() { Size = (uint)sizeof(TrustFile), Path = filePath };
            TrustData data = new() { Size = (uint)sizeof(TrustData), UiChoice = 2, UnionChoice = 1, File = &file };
            return WinVerifyTrust(nint.Zero, &policy, &data) == 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct TrustFile
    {
        public uint Size;
        public char* Path;
        public nint FileHandle;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct TrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public TrustFile* File;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern unsafe int WinVerifyTrust(nint window, Guid* action, TrustData* data);
}
