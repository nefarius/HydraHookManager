using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
        ["audio"] = "HydraHook-Audio.dll",
        ["locksmith"] = "HydraHook-Locksmith.dll"
    };

    private sealed record Release(Asset[]? Assets);
    private sealed record Asset(string? Name, string? Digest);

    public async Task<string> LatestDigestAsync(CancellationToken cancellationToken)
    {
        using HttpClient client = clientFactory.CreateClient(GitHubUpdateCheckService.ClientName);
        Release? release = await client.GetFromJsonAsync<Release>(
            "repos/nefarius/HydraHook/releases/latest", cancellationToken).ConfigureAwait(false);
        string? digest = release?.Assets?.FirstOrDefault(asset => asset?.Name == "HydraHook-x64.zip")?.Digest;
        if (digest is not { Length: 71 } || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            || !digest[7..].All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("Missing SHA-256 for the latest HydraHook x64 release.");
        }

        return digest[7..].ToUpperInvariant();
    }

    public async Task<(string Directory, string Digest)> DownloadAsync(
        string? expectedDigest = null, CancellationToken cancellationToken = default)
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
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        if (expectedDigest is not null && digest != expectedDigest)
        {
            throw new InvalidDataException("HydraHook release archive hash mismatch.");
        }

        string staging = Path.Combine(AppPaths.DataDirectory, "DemoTools", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using MemoryStream archive = new(bytes, writable: false);
            ExtractTools(archive, staging, inspector, HasValidSignature, timeout.Token);
            // Each install has its own path so an update cannot replace a loaded DLL.
            return (staging, digest);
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
                throw new InvalidDataException($"{name} is not an x64 DLL signed by the trusted HydraHook publisher.");
            }
        }

        if (expected.Any(name => name != Tools["locksmith"] && name != Tools["audio"] && !seen.Contains(name)))
        {
            throw new InvalidDataException("The HydraHook release is missing required demo tools.");
        }
    }

    // Same public-key pin as the core compatibility catalog. Certificate renewal
    // with the same key is allowed. Coordinate key rotation with the release pipeline.
    internal static bool IsPublisherKey(byte[] key) =>
        Convert.ToHexString(SHA256.HashData(key)) == "1AB2B262B3D9DE29FA2FBCFFF7E76A0A46EE787AFEB30AD41929EB89B1D7962E";

    private static unsafe bool HasValidSignature(string path)
    {
        // WINTRUST_ACTION_GENERIC_VERIFY_V2 checks the embedded Authenticode signature without displaying UI.
        Guid policy = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        fixed (char* filePath = path)
        {
            TrustFile file = new() { Size = (uint)sizeof(TrustFile), Path = filePath };
            TrustData data = new() { Size = (uint)sizeof(TrustData), UiChoice = 2, UnionChoice = 1, File = &file, StateAction = 1 };
            try
            {
                if (WinVerifyTrust(nint.Zero, &policy, &data) != 0 || data.StateData == 0)
                {
                    return false;
                }

                // Pin the signer Windows actually verified, not an arbitrary certificate in the file.
                nint provider = WTHelperProvDataFromStateData(data.StateData);
                nint signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, 0, 0);
                ProviderCertificate* leaf = signer == 0 ? null : WTHelperGetProvCertFromChain(signer, 0);
                if (leaf == null || leaf->Context == 0)
                {
                    return false;
                }

                using X509Certificate2 certificate = new(leaf->Context);
                return IsPublisherKey(certificate.GetPublicKey());
            }
            catch (CryptographicException)
            {
                return false;
            }
            finally
            {
                data.StateAction = 2;
                WinVerifyTrust(nint.Zero, &policy, &data);
            }
        }
    }

    // First two fields of CRYPT_PROVIDER_CERT.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public nint Context;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperProvDataFromStateData(nint state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint index, int counterSigner, uint counterIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern unsafe ProviderCertificate* WTHelperGetProvCertFromChain(nint signer, uint index);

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
