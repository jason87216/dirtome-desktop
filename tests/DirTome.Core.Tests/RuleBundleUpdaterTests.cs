using System.IO.Compression;
using System.Net;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DirTome.App.ViewModels;
using DirTome.Core.Ai;
using DirTome.Core.Rules;
using DirTome.Core.Settings;

namespace DirTome.Core.Tests;

public sealed class RuleBundleUpdaterTests
{
    private const string PublicKey = "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a";
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");

    // RFC 8032 §7.1, including TEST 1024 (1023 bytes) and SHA(abc).
    [Theory]
    [InlineData("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e06522490155" +
        "5fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    [InlineData("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da" +
        "085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    [InlineData("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac" +
        "18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    [InlineData("278117fc144c72340f67d0f2316e8386ceffbf2b2428c9c51fef7c597f1d426e",
        "08b8b2b733424243760fe426a4b54908632110a66c2f6591eabd3345e3e4eb98fa6e264bf09efe12ee50f8f54e9f77b1e355" +
        "f6c50544e23fb1433ddf73be84d879de7c0046dc4996d9e773f4bc9efe5738829adb26c81b37c93a1b270b20329d658675fc" +
        "6ea534e0810a4432826bf58c941efb65d57a338bbd2e26640f89ffbc1a858efcb8550ee3a5e1998bd177e93a7363c344fe6b" +
        "199ee5d02e82d522c4feba15452f80288a821a579116ec6dad2b3b310da903401aa62100ab5d1a36553e06203b33890cc9b8" +
        "32f79ef80560ccb9a39ce767967ed628c6ad573cb116dbefefd75499da96bd68a8a97b928a8bbc103b6621fcde2beca1231d" +
        "206be6cd9ec7aff6f6c94fcd7204ed3455c68c83f4a41da4af2b74ef5c53f1d8ac70bdcb7ed185ce81bd84359d44254d9562" +
        "9e9855a94a7c1958d1f8ada5d0532ed8a5aa3fb2d17ba70eb6248e594e1a2297acbbb39d502f1a8c6eb6f1ce22b3de1a1f40" +
        "cc24554119a831a9aad6079cad88425de6bde1a9187ebb6092cf67bf2b13fd65f27088d78b7e883c8759d2c4f5c65adb7553" +
        "878ad575f9fad878e80a0c9ba63bcbcc2732e69485bbc9c90bfbd62481d9089beccf80cfe2df16a2cf65bd92dd597b0707e0" +
        "917af48bbb75fed413d238f5555a7a569d80c3414a8d0859dc65a46128bab27af87a71314f318c782b23ebfe808b82b0ce26" +
        "401d2e22f04d83d1255dc51addd3b75a2b1ae0784504df543af8969be3ea7082ff7fc9888c144da2af58429ec96031dbcad3" +
        "dad9af0dcbaaaf268cb8fcffead94f3c7ca495e056a9b47acdb751fb73e666c6c655ade8297297d07ad1ba5e43f1bca32301" +
        "651339e22904cc8c42f58c30c04aafdb038dda0847dd988dcda6f3bfd15c4b4c4525004aa06eeff8ca61783aacec57fb3d1f" +
        "92b0fe2fd1a85f6724517b65e614ad6808d6f6ee34dff7310fdc82aebfd904b01e1dc54b2927094b2db68d6f903b68401ade" +
        "bf5a7e08d78ff4ef5d63653a65040cf9bfd4aca7984a74d37145986780fc0b16ac451649de6188a7dbdf191f64b5fc5e2ab4" +
        "7b57f7f7276cd419c17a3ca8e1b939ae49e488acba6b965610b5480109c8b17b80e1b7b750dfc7598d5d5011fd2dcc5600a3" +
        "2ef5b52a1ecc820e308aa342721aac0943bf6686b64b2579376504ccc493d97e6aed3fb0f9cd71a43dd497f01f17c0e2cb37" +
        "97aa2a2f256656168e6c496afc5fb93246f6b1116398a346f1a641f3b041e989f7914f90cc2c7fff357876e506b50d334ba7" +
        "7c225bc307ba537152f3f1610e4eafe595f6d9d90d11faa933a15ef1369546868a7f3a45a96768d40fd9d03412c091c6315c" +
        "f4fde7cb68606937380db2eaaa707b4c4185c32eddcdd306705e4dc1ffc872eeee475a64dfac86aba41c0618983f8741c5ef" +
        "68d3a101e8a3b8cac60c905c15fc910840b94c00a0b9d0",
        "0aab4c900501b3e24d7cdf4663326a3a87df5e4843b2cbdb67cbf6e460fec350" +
        "aa5371b1508f9f4528ecea23c436d94b5e8fcd4f681e30a6ac00a9704a188a03")]
    [InlineData("ec172b93ad5e563bf4932c70e1245034c35467ef2efd4d64ebf819683467e2bf",
        "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d" +
        "4423643ce80e2a9ac94fa54ca49f",
        "dc2a4459e7369633a52b1bf277839a00201009a3efbf3ecb69bea2186c26b589" +
        "09351fc9ac90b3ecfdfbc7c66431e0303dca179c138ac17ad9bef1177331a704")]
    public void VerifiesRfc8032AndRejectsModifiedOrNonCanonicalSignatures(string key, string hex, string signed)
    {
        var pk = Convert.FromHexString(key);
        var message = Convert.FromHexString(hex);
        var signature = Convert.FromHexString(signed);
        Assert.True(Ed25519Verifier.Verify(pk, message, signature));
        Assert.False(Ed25519Verifier.Verify(pk[..31], message, signature));
        Assert.False(Ed25519Verifier.Verify(pk, message, signature[..63]));
        signature[0] ^= 1;
        Assert.False(Ed25519Verifier.Verify(pk, message, signature));
        signature[0] ^= 1;
        var s = new BigInteger(signature.AsSpan(32), isUnsigned: true);
        (s + L).ToByteArray(isUnsigned: true).CopyTo(signature, 32);
        Assert.False(Ed25519Verifier.Verify(pk, message, signature));
        L.ToByteArray(isUnsigned: true).CopyTo(signature, 32);
        Assert.False(Ed25519Verifier.Verify(pk, message, signature));
    }

    [Fact]
    public void RejectsInvalidPointsAndIdentityPublicKey()
    {
        var identity = new byte[32];
        identity[0] = 1;
        var signature = new byte[64];
        signature[0] = 1;
        Assert.False(Ed25519Verifier.Verify(identity, [], signature));
        identity[31] = 128;
        Assert.False(Ed25519Verifier.Verify(identity, [], signature));
        var p = ((BigInteger.One << 255) - 19).ToByteArray(isUnsigned: true);
        Assert.False(Ed25519Verifier.Verify(p, [], signature));
        Assert.False(Ed25519Verifier.Verify(new byte[32], [], signature));
    }

    [Fact]
    public void SupportsRawSignatureAndTextEncodingsWithExactLengths()
    {
        var pk = Convert.FromHexString(PublicKey);
        var raw = RandomNumberGenerator.GetBytes(64);
        Assert.True(Ed25519Verifier.TryParseSignature(raw, out var binary));
        Assert.Equal(raw, binary);
        foreach (var text in new[] { PublicKey, Convert.ToBase64String(pk) })
        {
            Assert.True(Ed25519Verifier.TryParsePublicKey(text, out var key));
            Assert.Equal(pk, key);
        }
        foreach (var text in new[] { Convert.ToHexString(raw), Convert.ToBase64String(raw) })
        {
            Assert.True(Ed25519Verifier.TryParseSignature(Encoding.UTF8.GetBytes($" {text}\r\n"), out var decoded));
            Assert.Equal(raw, decoded);
        }
        Assert.False(Ed25519Verifier.TryParsePublicKey(null, out _));
        Assert.False(Ed25519Verifier.TryParsePublicKey(Convert.ToBase64String(raw), out _));
        Assert.False(Ed25519Verifier.TryParseSignature(Encoding.UTF8.GetBytes(Convert.ToBase64String(pk)), out _));
        Assert.False(Ed25519Verifier.TryParseSignature([0xff], out _));
    }

    // Test-only signer, RFC 8032 §7.1 Test 1 public example seed. No signing code in the app.
    private static byte[] Sign(byte[] message)
    {
        var seed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
        var expanded = SHA512.HashData(seed);
        expanded[0] &= 248;
        expanded[31] = (byte)((expanded[31] & 63) | 64);
        var secret = new BigInteger(expanded.AsSpan(0, 32), isUnsigned: true);
        var nonce = Hash([.. expanded[32..], .. message]);
        var r = EncodeMultiple(nonce);
        var k = Hash([.. r, .. Convert.FromHexString(PublicKey), .. message]);
        var signature = new byte[64];
        r.CopyTo(signature, 0);
        ((nonce + k * secret) % L).ToByteArray(isUnsigned: true).CopyTo(signature, 32);
        return signature;

        static BigInteger Hash(byte[] data) => new BigInteger(SHA512.HashData(data), isUnsigned: true) % L;
    }

    private static byte[] EncodeMultiple(BigInteger n)
    {
        var p = (BigInteger.One << 255) - 19;
        var d = BigInteger.Parse("37095705934669439343138083508754565189542113879843219016388785533085940283555");
        var x = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202");
        var y = BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960");
        var point = (x, y, BigInteger.One);
        var result = (BigInteger.Zero, BigInteger.One, BigInteger.One);
        for (; n > 0; n >>= 1)
        {
            if (!n.IsEven) result = Add(result, point);
            point = Add(point, point);
        }
        var inverse = BigInteger.ModPow(result.Item3, p - 2, p);
        var encoded = (result.Item2 * inverse % p + p) % p;
        if (!((result.Item1 * inverse % p + p) % p).IsEven) encoded |= BigInteger.One << 255;
        var bytes = new byte[32];
        encoded.TryWriteBytes(bytes, out _, isUnsigned: true);
        return bytes;

        (BigInteger, BigInteger, BigInteger) Add((BigInteger X, BigInteger Y, BigInteger Z) a,
            (BigInteger X, BigInteger Y, BigInteger Z) b)
        {
            var z = a.Z * b.Z % p;
            var xx = a.X * b.X % p;
            var yy = a.Y * b.Y % p;
            var t = d * xx * yy % p;
            var f = (z * z - t) % p;
            var g = (z * z + t) % p;
            return (z * f * (a.X * b.Y + a.Y * b.X) % p, z * g * (yy + xx) % p, f * g % p);
        }
    }

    private const string FileName = RuleBundleLoader.FileName;
    private const string Manifest = "manifest.json";
    private const string Signature = Manifest + ".sig";

    private static byte[] Compress(byte[] raw)
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Fastest)) gzip.Write(raw);
        return stream.ToArray();
    }

    private static byte[] Bundle(int revision) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = 1, revision, platform = "windows", locale = "zh-TW", rules = Array.Empty<object>()
    });

    private sealed class Release : HttpMessageHandler
    {
        public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("DirTome-update-").FullName;
        public string Target => Path.Combine(DirectoryPath, FileName);
        public RuleUpdateOptions Options => new() { Ed25519PublicKey = PublicKey, TargetRulesDirectory = DirectoryPath };
        public Dictionary<string, byte[]> Assets { get; } = [];
        public List<Uri> Requests { get; } = [];
        public string Host { get; set; } = "https://github.com";
        public string? Redirect { get; set; }

        public Release(string? fault = null)
        {
            var raw = fault == "rules" ? """{"schema":1,"revision":2,"rules":[{}]}"""u8.ToArray()
                : Bundle(fault == "revision" ? 3 : 2);
            var gzip = fault == "gzip" ? new byte[30] : Compress(raw);
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                manifest_schema = fault == "manifest_schema" ? 2 : 1,
                schema = fault == "schema" ? 2 : 1,
                revision = fault == "zero" ? 0 : 2,
                min_app_version = fault == "version" ? "0.2.0" : "0.1.0",
                published_at = "2026-12-23T02:53:10Z",
                artifacts = new[] { new
                {
                    platform = "windows", locale = fault == "locale" ? "en" : "zh-TW", file = FileName,
                    gzip_bytes = gzip.Length + (fault == "size" ? 1 : 0),
                    raw_bytes = raw.Length + (fault == "raw" ? 1 : 0),
                    sha256 = fault == "hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(gzip)).ToLowerInvariant()
                } }
            });
            Assets[Manifest] = manifest;
            Assets[Signature] = Sign(manifest);
            Assets[FileName] = gzip;
            File.WriteAllBytes(Target, Compress(Bundle(1)));
        }

        public Task<RuleUpdateResult> Update(int? revision = 1, RuleUpdateOptions? options = null) =>
            new RuleBundleUpdater(options ?? Options, this).UpdateAsync(revision);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            Requests.Add(url);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("DirTome-Desktop", request.Headers.UserAgent.ToString());
            if (url.Host == "api.github.com")
            {
                Assert.Contains("application/vnd.github+json", request.Headers.Accept.ToString());
                return Reply(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    assets = Assets.Keys.Select(name => new { name, browser_download_url = $"{Host}/{name}" })
                }));
            }
            if (Redirect != null && url.Host == "github.com" && url.AbsolutePath == "/" + FileName)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(Redirect) } });
            return Reply(Assets[url.Segments.Last()]);

            static Task<HttpResponseMessage> Reply(byte[] data) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Directory.Delete(DirectoryPath, recursive: true);
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bad key")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task UnconfiguredKeyNeverContactsNetwork(string? key)
    {
        using var release = new Release();
        var result = await release.Update(options: release.Options with { Ed25519PublicKey = key });
        Assert.Equal(RuleUpdateStatus.NotConfigured, result.Status);
        Assert.False(result.Succeeded);
        Assert.Empty(release.Requests);
    }

    [Theory]
    [InlineData("missing", RuleUpdateStatus.MissingSignature)]
    [InlineData("tamper", RuleUpdateStatus.InvalidSignature)]
    [InlineData("signature", RuleUpdateStatus.InvalidSignature)]
    [InlineData("manifest_schema", RuleUpdateStatus.InvalidManifest)]
    [InlineData("schema", RuleUpdateStatus.InvalidManifest)]
    [InlineData("zero", RuleUpdateStatus.InvalidManifest)]
    [InlineData("locale", RuleUpdateStatus.InvalidManifest)]
    [InlineData("version", RuleUpdateStatus.AppVersionTooOld)]
    public async Task RejectsUntrustedOrIncompatibleManifestBeforeBundleDownload(string fault, RuleUpdateStatus status)
    {
        using var release = new Release(fault);
        if (fault == "missing") release.Assets.Remove(Signature);
        if (fault == "tamper") release.Assets[Manifest] = [.. release.Assets[Manifest], 32];
        if (fault == "signature") release.Assets[Signature][0] ^= 1;
        var result = await release.Update();
        Assert.Equal(status, result.Status);
        Assert.False(result.Succeeded);
        Assert.DoesNotContain(release.Requests, u => u.AbsolutePath.EndsWith(FileName));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task EqualOrOlderRevisionSkipsDownload(int current)
    {
        using var release = new Release();
        var result = await release.Update(current);
        Assert.Equal(RuleUpdateStatus.AlreadyUpToDate, result.Status);
        Assert.Equal(2, result.RemoteRevision);
        Assert.True(result.Succeeded);
        Assert.False(result.InstalledNewBundle);
        Assert.DoesNotContain(release.Requests, u => u.AbsolutePath.EndsWith(FileName));
    }

    [Theory]
    [InlineData("size")]
    [InlineData("raw")]
    [InlineData("hash")]
    [InlineData("gzip")]
    [InlineData("revision")]
    [InlineData("rules")]
    public async Task BadBundlePreservesExistingFileAndRemovesTemporaryFiles(string fault)
    {
        using var release = new Release(fault);
        var existing = File.ReadAllBytes(release.Target);
        var result = await release.Update();
        Assert.Equal(RuleUpdateStatus.IntegrityCheckFailed, result.Status);
        Assert.False(result.InstalledNewBundle);
        Assert.Equal(existing, File.ReadAllBytes(release.Target));
        Assert.Single(Directory.GetFileSystemEntries(release.DirectoryPath));
    }

    [Theory]
    [InlineData("http://github.com")]
    [InlineData("https://github.com.invalid")]
    public async Task BlocksUntrustedApiAssetAndRedirectBeforeSending(string host)
    {
        using var release = new Release();
        Assert.False((await release.Update(options: release.Options with { LatestReleaseApiUrl = host })).Succeeded);
        Assert.Empty(release.Requests);
        release.Host = host;
        Assert.False((await release.Update()).Succeeded);
        Assert.Single(release.Requests);
        release.Host = "https://github.com";
        release.Redirect = host + "/" + FileName;
        Assert.False((await release.Update()).Succeeded);
        Assert.DoesNotContain(release.Requests, u => u.GetLeftPart(UriPartial.Authority) == host);
    }

    [Theory]
    [InlineData(Manifest, 1048577)]
    [InlineData(Signature, 1025)]
    [InlineData(FileName, 8388609)]
    public async Task EnforcesResponseLimits(string asset, int size)
    {
        using var release = new Release();
        release.Assets[asset] = new byte[size];
        Assert.False((await release.Update()).Succeeded);
        Assert.Equal(1, RuleBundleLoader.LoadDefaultWithInfo(release.Target).Revision);
    }

    [Fact]
    public async Task SignedReleaseFollowsAllowedRedirectAndAtomicallyReplacesBundle()
    {
        using var release = new Release { Redirect = "https://release-assets.githubusercontent.com/" + FileName };
        var result = await release.Update();
        Assert.Equal(RuleUpdateStatus.Updated, result.Status);
        Assert.True(result.Succeeded);
        Assert.True(result.InstalledNewBundle);
        Assert.Equal(2, result.RemoteRevision);
        Assert.Equal(release.Target, result.InstalledPath);
        Assert.Equal(release.Assets[FileName], File.ReadAllBytes(release.Target));
        Assert.Single(Directory.GetFileSystemEntries(release.DirectoryPath));
        Assert.Equal(2, RuleBundleLoader.LoadDefaultWithInfo(result.InstalledPath).Revision);
        Assert.Contains(release.Requests, u => u.Host == "release-assets.githubusercontent.com");
    }

    private sealed class PendingUpdate : IRuleBundleUpdater
    {
        public TaskCompletionSource<RuleUpdateResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }
        public List<int?> Revisions { get; } = [];
        public Task<RuleUpdateResult> UpdateAsync(int? currentRevision, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            Revisions.Add(currentRevision);
            return Completion.Task;
        }
    }

    private static SettingsViewModel Settings(Release release, PendingUpdate updater,
        Action<AppSettings?, RuleBundleLoadResult?> apply) =>
        new(new AppSettings { CustomRulesFilePath = release.Target },
            new JsonSettingsStore(Path.Combine(release.DirectoryPath, "settings.json")),
            new InMemorySecretStore(), new HttpAiExplanationClient(), null!,
            new([], null, 1, false, "previous error"), release.DirectoryPath, "", apply, ruleUpdater: updater);

    [Fact]
    public async Task SettingsDisablesEditsThenReloadsCustomSourceWithoutReapplyingSettings()
    {
        using var release = new Release();
        var updater = new PendingUpdate();
        var applied = new List<(AppSettings? Saved, RuleBundleLoadResult? Bundle)>();
        var vm = Settings(release, updater, (settings, rules) => applied.Add((settings, rules)));
        vm.ShowHiddenFiles = true;
        var changed = new HashSet<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        Assert.True(vm.CheckRuleUpdateCommand.CanExecute(null));
        var pending = vm.CheckRuleUpdateCommand.ExecuteAsync();
        Assert.True(vm.IsUpdatingRules);
        Assert.False(vm.CanEdit);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.False(vm.ReloadRulesCommand.CanExecute(null));
        Assert.False(vm.CheckRuleUpdateCommand.CanExecute(null));
        await vm.CheckRuleUpdateCommand.ExecuteAsync();
        Assert.Equal(1, Assert.Single(updater.Revisions));
        File.WriteAllBytes(release.Target, Compress(Bundle(5)));
        updater.Completion.SetResult(new(RuleUpdateStatus.Updated, "ok", 6, Path.Combine(release.DirectoryPath, "other.gz")));
        await pending;
        Assert.True(vm.CanEdit);
        Assert.False(vm.IsUpdatingRules);
        Assert.True(vm.RuleUpdateSucceeded);
        Assert.False(string.IsNullOrWhiteSpace(vm.RuleUpdateMessage));
        Assert.True(vm.CheckRuleUpdateCommand.CanExecute(null));
        Assert.True(vm.SaveCommand.CanExecute(null));
        Assert.True(vm.RulesLoaded);
        Assert.Equal(5, vm.RulesRevision);
        Assert.Equal(release.Target, vm.RulesSourcePath);
        Assert.Null(vm.RulesErrorMessage);
        Assert.Equal(0, vm.RulesCount);
        Assert.Contains(nameof(vm.RulesRevision), changed);
        Assert.Contains(nameof(vm.RulesCount), changed);
        Assert.Contains(nameof(vm.RulesLoaded), changed);
        Assert.Contains(nameof(vm.RulesSourcePath), changed);
        Assert.Contains(nameof(vm.RulesErrorMessage), changed);
        var actual = Assert.Single(applied);
        Assert.Null(actual.Saved);
        Assert.Equal(5, actual.Bundle?.Revision);
        Assert.True(vm.HasUnsavedChanges);
    }

    [Theory]
    [InlineData(RuleUpdateStatus.AlreadyUpToDate)]
    [InlineData(RuleUpdateStatus.InvalidSignature)]
    [InlineData(null)]
    public async Task SettingsPreservesActiveRulesWhenNothingWasInstalled(RuleUpdateStatus? status)
    {
        using var release = new Release();
        var updater = new PendingUpdate();
        var calls = 0;
        var vm = Settings(release, updater, (_, _) => calls++);
        if (status.HasValue) updater.Completion.SetResult(new(status.Value, "result"));
        else updater.Completion.SetException(new IOException("private-error"));
        await vm.CheckRuleUpdateCommand.ExecuteAsync();
        Assert.Equal(0, calls);
        Assert.Equal(1, vm.RulesRevision);
        Assert.True(vm.CanEdit);
        Assert.False(vm.IsUpdatingRules);
        Assert.False(string.IsNullOrWhiteSpace(vm.RuleUpdateMessage));
        Assert.DoesNotContain("private-error", vm.RuleUpdateMessage);
        Assert.Equal(status == RuleUpdateStatus.AlreadyUpToDate, vm.RuleUpdateSucceeded);
    }

    [Fact]
    public async Task ClosedSettingsIgnoresLateUpdateEvenWhenUpdaterIgnoresCancellation()
    {
        using var release = new Release();
        var updater = new PendingUpdate();
        int applied = 0;
        var vm = Settings(release, updater, (_, _) => applied++);
        var pending = vm.CheckRuleUpdateCommand.ExecuteAsync();
        vm.CancelPending();
        vm.CancelPending();
        File.WriteAllBytes(release.Target, Compress(Bundle(5)));
        updater.Completion.SetResult(new(RuleUpdateStatus.Updated, "ok"));
        await pending;
        Assert.Equal(0, applied);
        Assert.True(updater.Token.IsCancellationRequested);
        Assert.Equal(1, vm.RulesRevision);
        Assert.False(vm.CheckRuleUpdateCommand.CanExecute(null));
    }

    [Fact]
    public async Task OnlineUpdateIgnoresUnsavedPath()
    {
        using var release = new Release();
        var updater = new PendingUpdate();
        var applied = new List<(AppSettings? Settings, RuleBundleLoadResult? Rules)>();
        var vm = Settings(release, updater, (settings, rules) => applied.Add((settings, rules)));
        var draft = Path.Combine(release.DirectoryPath, "draft.gz");
        File.WriteAllBytes(draft, Compress(Bundle(99)));
        vm.CustomRulesFilePath = draft;
        File.WriteAllBytes(release.Target, Compress(Bundle(5)));
        updater.Completion.SetResult(new(RuleUpdateStatus.Updated, "ok"));
        await vm.CheckRuleUpdateCommand.ExecuteAsync();
        var update = Assert.Single(applied);
        Assert.Equal(5, update.Rules?.Revision);
        Assert.Null(update.Settings);
        Assert.Equal(release.Target, vm.RulesSourcePath);
        Assert.Equal(draft, vm.CustomRulesFilePath);
        Assert.True(vm.HasUnsavedChanges);
    }

    [Fact]
    public async Task FailedReloadPreservesWorkingBundle()
    {
        using var release = new Release();
        var updater = new PendingUpdate();
        int applied = 0;
        var vm = Settings(release, updater, (_, _) => applied++);
        await vm.ReloadRulesCommand.ExecuteAsync();
        Assert.True(vm.RulesLoaded);
        var before = applied;
        File.WriteAllText(release.Target, "invalid");
        updater.Completion.SetResult(new(RuleUpdateStatus.Updated, "ok"));
        await vm.CheckRuleUpdateCommand.ExecuteAsync();
        Assert.Equal(before, applied);
        Assert.True(vm.RulesLoaded);
        Assert.Equal(1, vm.RulesRevision);
        Assert.False(vm.RuleUpdateSucceeded);
        Assert.False(string.IsNullOrWhiteSpace(vm.RuleUpdateMessage));
    }

    [Fact]
    public async Task InvalidUnicodeInSignedManifestReturnsInvalidManifest()
    {
        using var release = new Release();
        var manifest = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(release.Assets[Manifest])
            .Replace("0.1.0", @"\uD800"));
        release.Assets[Manifest] = manifest;
        release.Assets[Signature] = Sign(manifest);
        Assert.Equal(RuleUpdateStatus.InvalidManifest, (await release.Update()).Status);
    }

    [Fact]
    public void PublicUpdaterCannotAcceptAnExternalTransport()
    {
        Assert.DoesNotContain(typeof(RuleBundleUpdater).GetConstructors().SelectMany(c => c.GetParameters()),
            p => typeof(HttpMessageHandler).IsAssignableFrom(p.ParameterType));
    }

    [Fact]
    public async Task InstallerWaitsAndRechecksRevisionInsideDirectoryMutex()
    {
        using var release = new Release();
        var newer = Compress(Bundle(7));
        var key = Encoding.UTF8.GetBytes(Path.GetFullPath(release.DirectoryPath).ToUpperInvariant());
        using var mutex = new Mutex(false, @"Local\DirTome-RulesUpdate-" + Convert.ToHexString(SHA256.HashData(key)));
        var options = release.Options with { TargetRulesDirectory = release.DirectoryPath + Path.DirectorySeparatorChar };
        mutex.WaitOne();
        Task<RuleUpdateResult> pending;
        bool installedWhileLocked;
        try
        {
            pending = Task.Run(() => release.Update(options: options));
            Assert.True(SpinWait.SpinUntil(() => pending.IsCompleted ||
                Directory.EnumerateFiles(release.DirectoryPath).Skip(1).Any(), TimeSpan.FromSeconds(10)));
            installedWhileLocked = SpinWait.SpinUntil(() => pending.IsCompleted, TimeSpan.FromMilliseconds(500));
            File.WriteAllBytes(release.Target, newer);
        }
        finally { mutex.ReleaseMutex(); }

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(installedWhileLocked);
        Assert.Equal(RuleUpdateStatus.AlreadyUpToDate, result.Status);
        Assert.Equal(newer, File.ReadAllBytes(release.Target));
        Assert.Single(Directory.GetFileSystemEntries(release.DirectoryPath));
    }

    [Fact]
    public async Task ReplacedStagingFileIsNeitherInstalledNorDeleted()
    {
        using var release = new Release();
        var key = Encoding.UTF8.GetBytes(Path.GetFullPath(release.DirectoryPath).ToUpperInvariant());
        using var mutex = new Mutex(false, @"Local\DirTome-RulesUpdate-" + Convert.ToHexString(SHA256.HashData(key)));
        mutex.WaitOne();
        Task<RuleUpdateResult> pending;
        string staging;
        try
        {
            pending = Task.Run(() => release.Update());
            Assert.True(SpinWait.SpinUntil(() =>
            {
                var file = Directory.GetFiles(release.DirectoryPath).SingleOrDefault(p => p != release.Target);
                if (file == null) return false;
                try { File.Move(file, file + ".original"); }
                catch (IOException) { return false; }
                return true;
            }, TimeSpan.FromSeconds(10)));
            staging = Directory.GetFiles(release.DirectoryPath, "*.original").Single()[..^9];
            File.WriteAllBytes(staging, release.Assets[FileName]);
        }
        finally { mutex.ReleaseMutex(); }
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(result.InstalledNewBundle);
        Assert.Equal(1, RuleBundleLoader.LoadDefaultWithInfo(release.Target).Revision);
        Assert.True(File.Exists(staging));
    }

    [Fact]
    public async Task DoesNotDowngradeNewerDefaultWhenCustomRevisionIsOlder()
    {
        using var release = new Release();
        var existing = Compress(Bundle(7));
        File.WriteAllBytes(release.Target, existing);
        Assert.Equal(RuleUpdateStatus.AlreadyUpToDate, (await release.Update(1)).Status);
        Assert.Equal(existing, File.ReadAllBytes(release.Target));
        Assert.Single(Directory.GetFileSystemEntries(release.DirectoryPath));
    }

    [Fact]
    public async Task OfflineTargetIsNeverOverwritten()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var release = new Release();
        var existing = File.ReadAllBytes(release.Target);
        var attributes = File.GetAttributes(release.Target);
        File.SetAttributes(release.Target, attributes | FileAttributes.Offline);
        try { Assert.Equal(RuleUpdateStatus.FileSystemError, (await release.Update()).Status); }
        finally { File.SetAttributes(release.Target, attributes); }
        Assert.Equal(existing, File.ReadAllBytes(release.Target));
        Assert.Single(Directory.GetFileSystemEntries(release.DirectoryPath));
    }

    [Fact]
    public async Task LockedTargetLeavesNoPartialDownload()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var release = new Release();
        var existing = File.ReadAllBytes(release.Target);
        using (File.Open(release.Target, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(RuleUpdateStatus.FileSystemError, (await release.Update()).Status);
        Assert.Equal(existing, File.ReadAllBytes(release.Target));
        Assert.Single(Directory.GetFileSystemEntries(release.DirectoryPath));
    }

    private sealed class Unavailable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("private-error");
    }

    [Fact]
    public async Task NetworkFailureDoesNotLeakTransportError()
    {
        using var release = new Release();
        using var handler = new Unavailable();
        var result = await new RuleBundleUpdater(release.Options, handler).UpdateAsync(null);
        Assert.Equal(RuleUpdateStatus.NetworkError, result.Status);
        Assert.DoesNotContain("private-error", result.Message);
    }
}
