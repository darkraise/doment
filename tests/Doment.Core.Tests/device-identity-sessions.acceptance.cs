using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Doment.Core.Seams;
using Doment.Core.Security;
using Doment.Protocol.Secure;
using Doment.Simulation;

namespace Doment.Core.Tests;

/// <summary>
/// Acceptance tests of the device-identity-sessions spec for Doment.Core (A1, A2, A3, A7, A10, A11, A17, A18, A28).
/// Expectations are literal values from sections 4 to 7 of the spec.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class DeviceIdentitySessionsCoreAcceptance : IDisposable
{
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0700 = Mode0600 | UnixFileMode.UserExecute;

    private readonly string root = Directory.CreateTempSubdirectory("doment-qa-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    private string StateDir => Path.Combine(root, "st");

    private string KeyPath => Path.Combine(StateDir, "device-key.pem");

    private static IDeviceKey Open(IDeviceKeyStore store)
    {
        KeyStoreResult result = store.Open(out IDeviceKey? key);
        Assert.Equal(KeyStoreStatus.Ok, result.Status);
        return key!;
    }

    // ---- A1 ----------------------------------------------------------------------------------------------------

    [Fact]
    public void a1_first_run_creates_a_0600_key_file_in_a_0700_directory_and_a_second_run_gives_the_same_id()
    {
        Assert.False(Directory.Exists(StateDir));

        using IDeviceKey first = Open(new KeyFileStore(StateDir));

        Assert.Equal(Mode0700, File.GetUnixFileMode(StateDir));
        Assert.Equal(Mode0600, File.GetUnixFileMode(KeyPath));
        using IDeviceKey second = Open(new KeyFileStore(StateDir));
        Assert.Equal(first.Id.Display, second.Id.Display);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(52, first.Id.Full.Length);
        Assert.Equal(Mode0600, File.GetUnixFileMode(KeyPath));
    }

    // ---- A2 ----------------------------------------------------------------------------------------------------

    public static TheoryData<string> Spoils =>
        [
            "directory 0750",
            "directory 0701",
            "file 0640",
            "file 0604",
            "file 0660",
            "not a key",
            "empty file",
            "P-384 key",
            "RSA key",
        ];

    [Theory]
    [MemberData(nameof(Spoils))]
    public void a2_an_exposed_or_corrupt_state_is_refused_names_the_path_and_leaves_the_file_unchanged(string spoil)
    {
        Open(new KeyFileStore(StateDir)).Dispose();
        switch (spoil)
        {
            case "directory 0750":
                File.SetUnixFileMode(StateDir, Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
                break;
            case "directory 0701":
                File.SetUnixFileMode(StateDir, Mode0700 | UnixFileMode.OtherExecute);
                break;
            case "file 0640":
                File.SetUnixFileMode(KeyPath, Mode0600 | UnixFileMode.GroupRead);
                break;
            case "file 0604":
                File.SetUnixFileMode(KeyPath, Mode0600 | UnixFileMode.OtherRead);
                break;
            case "file 0660":
                File.SetUnixFileMode(KeyPath, Mode0600 | UnixFileMode.GroupWrite);
                break;
            case "not a key":
                File.WriteAllText(KeyPath, "this is not a key");
                break;
            case "empty file":
                File.WriteAllBytes(KeyPath, []);
                break;
            case "P-384 key":
                using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
                {
                    File.WriteAllText(KeyPath, p384.ExportPkcs8PrivateKeyPem());
                }

                break;
            case "RSA key":
                using (var rsa = RSA.Create(2048))
                {
                    File.WriteAllText(KeyPath, rsa.ExportPkcs8PrivateKeyPem());
                }

                break;
        }

        byte[] bytes = File.ReadAllBytes(KeyPath);
        UnixFileMode fileMode = File.GetUnixFileMode(KeyPath);
        UnixFileMode directoryMode = File.GetUnixFileMode(StateDir);

        KeyStoreResult result = new KeyFileStore(StateDir).Open(out IDeviceKey? key);

        Assert.Null(key);
        Assert.NotEqual(KeyStoreStatus.Ok, result.Status);
        Assert.NotNull(result.Path);
        Assert.StartsWith(StateDir, result.Path, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(result.Detail));
        if (spoil.StartsWith("directory", StringComparison.Ordinal))
        {
            Assert.Equal(KeyStoreStatus.Exposed, result.Status);
        }
        else if (spoil.StartsWith("file", StringComparison.Ordinal))
        {
            Assert.Equal(KeyStoreStatus.Exposed, result.Status);
            Assert.Equal(KeyPath, result.Path);
        }
        else
        {
            Assert.Equal(KeyStoreStatus.Corrupt, result.Status);
            Assert.Equal(KeyPath, result.Path);
        }

        Assert.Equal(bytes, File.ReadAllBytes(KeyPath));
        Assert.Equal(fileMode, File.GetUnixFileMode(KeyPath));
        Assert.Equal(directoryMode, File.GetUnixFileMode(StateDir));
    }

    // ---- A3 ----------------------------------------------------------------------------------------------------

    public static TheoryData<string> Stores => ["SimulatedKeyStore", "KeyFileStore"];

    private IDeviceKeyStore NewStore(string kind) =>
        kind == "SimulatedKeyStore" ? new SimulatedKeyStore(7) : new KeyFileStore(StateDir);

    [Theory]
    [MemberData(nameof(Stores))]
    public void a3_a_second_open_gives_the_same_id_and_key(string kind)
    {
        IDeviceKeyStore store = NewStore(kind);

        using IDeviceKey a = Open(store);
        using IDeviceKey b = Open(store);

        Assert.Equal(a.Id, b.Id);
        Assert.Equal(a.PublicKey.ToArray(), b.PublicKey.ToArray());
        Assert.Equal(91, a.PublicKey.Length);
        Assert.Equal(DeviceId.FromPublicKey(a.PublicKey.Span), a.Id);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public void a3_signatures_verify_with_the_public_key_and_fail_after_a_changed_byte(string kind)
    {
        using IDeviceKey key = Open(NewStore(kind));
        byte[] content = "doment acceptance content"u8.ToArray();
        var signature = new byte[64];

        Assert.Equal(KeyStoreStatus.Ok, key.Sign(content, signature));

        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(key.PublicKey.Span, out _);
        Assert.True(
            verifier.VerifyData(content, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
        );
        for (int i = 0; i < content.Length; i++)
        {
            byte[] changed = (byte[])content.Clone();
            changed[i] ^= 0x01;
            Assert.False(
                verifier.VerifyData(
                    changed,
                    signature,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation
                )
            );
        }

        byte[] badSignature = (byte[])signature.Clone();
        badSignature[10] ^= 0x01;
        Assert.False(
            verifier.VerifyData(
                content,
                badSignature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation
            )
        );
    }

    [Fact]
    public void a3_every_status_other_than_ok_carries_a_path_and_a_detail_and_a_failed_sign_returns_no_signature()
    {
        var simulated = new SimulatedKeyStore(3);
        using (IDeviceKey key = Open(simulated))
        {
            simulated.SignStatus = KeyStoreStatus.Failed;
            var signature = new byte[64];
            Assert.Equal(KeyStoreStatus.Failed, key.Sign("x"u8, signature));
            Assert.All(signature, b => Assert.Equal(0, b));
        }

        foreach (
            KeyStoreStatus status in new[]
            {
                KeyStoreStatus.Exposed,
                KeyStoreStatus.Corrupt,
                KeyStoreStatus.Unavailable,
                KeyStoreStatus.Failed,
            }
        )
        {
            simulated.OpenStatus = status;
            KeyStoreResult result = simulated.Open(out IDeviceKey? none);
            Assert.Null(none);
            Assert.Equal(status, result.Status);
            Assert.False(string.IsNullOrEmpty(result.Path));
            Assert.False(string.IsNullOrEmpty(result.Detail));
        }

        string plain = Path.Combine(root, "a-file");
        File.WriteAllText(plain, "");
        KeyStoreResult fileResult = new KeyFileStore(plain).Open(out IDeviceKey? noKey);
        Assert.Null(noKey);
        Assert.NotEqual(KeyStoreStatus.Ok, fileResult.Status);
        Assert.False(string.IsNullOrEmpty(fileResult.Path));
        Assert.False(string.IsNullOrEmpty(fileResult.Detail));
    }

    [Fact]
    public void a3_the_interfaces_have_exactly_the_members_of_section_4()
    {
        string[] Members(Type type) =>
            [
                .. type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Where(m => m is not (MethodInfo { IsSpecialName: true }))
                    .Select(m => $"{m.MemberType} {m.Name}")
                    .Order(StringComparer.Ordinal),
            ];

        Assert.Equal(["Method Open"], Members(typeof(IDeviceKeyStore)));
        Assert.Equal(["Method Sign", "Property Id", "Property PublicKey"], Members(typeof(IDeviceKey)));
        Assert.Equal([typeof(IDisposable)], typeof(IDeviceKey).GetInterfaces());
        Assert.Equal(
            ["Exposed", "Corrupt", "Unavailable", "Failed", "Ok"],
            Enum.GetNames<KeyStoreStatus>().Where(n => n != "Ok").Append("Ok")
        );
    }

    // ---- A28 (matcher) ------------------------------------------------------------------------------------------

    [Fact]
    public void a28_an_id_prefix_matching_two_entries_is_refused()
    {
        var hashA = new byte[32];
        var hashB = new byte[32];
        for (int i = 0; i < 32; i++)
        {
            hashA[i] = (byte)(i * 3 + 1);
            hashB[i] = hashA[i];
        }

        hashB[12] ^= 0x55;
        var other = new byte[32];
        Array.Fill(other, (byte)0xEE);
        DeviceId a = DeviceId.FromHash(hashA);
        DeviceId b = DeviceId.FromHash(hashB);
        DeviceId c = DeviceId.FromHash(other);
        Assert.Equal(a.Display, b.Display);
        Assert.NotEqual(a.Full, b.Full);
        DeviceId[] all = [a, b, c];

        Assert.Equal(IdMatch.Many, DeviceId.Match(a.Display, all, out int index));
        Assert.Equal(-1, index);
        Assert.Equal(
            IdMatch.Many,
            DeviceId.Match(a.Display.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant(), all, out _)
        );
        Assert.Equal(IdMatch.One, DeviceId.Match(a.Full, all, out index));
        Assert.Equal(0, index);
        Assert.Equal(IdMatch.One, DeviceId.Match(b.Full.ToLowerInvariant(), all, out index));
        Assert.Equal(1, index);
        Assert.Equal(IdMatch.One, DeviceId.Match(c.Display, all, out index));
        Assert.Equal(2, index);
        Assert.Equal(IdMatch.None, DeviceId.Match("AAAA-AAAA-AAAA-AAAA", all, out _));
        Assert.Equal(IdMatch.Malformed, DeviceId.Match(c.Full[..10], all, out _));
    }

    // ---- pairing ------------------------------------------------------------------------------------------------

    private sealed class Honest(IDeviceKey clientKey, IDeviceKey hostKey) : IDisposable
    {
        public PairingInitiator Client { get; } = new(clientKey, "laptop"u8.ToArray());

        public PairingResponder Host { get; } = new(hostKey, "studio"u8.ToArray());

        public byte[] Hello = new byte[1300];
        public byte[] Commit = new byte[1300];
        public byte[] Nonce = new byte[1300];
        public byte[] Reveal = new byte[1300];
        public byte[] Confirm = new byte[1300];
        public int HelloLength;
        public int CommitLength;
        public int NonceLength;
        public int RevealLength;
        public int ConfirmLength;
        public int ClientCode;
        public int HostCode;

        public ReadOnlySpan<byte> HelloBytes => Hello.AsSpan(0, HelloLength);

        public ReadOnlySpan<byte> CommitBytes => Commit.AsSpan(0, CommitLength);

        public ReadOnlySpan<byte> NonceBytes => Nonce.AsSpan(0, NonceLength);

        public ReadOnlySpan<byte> RevealBytes => Reveal.AsSpan(0, RevealLength);

        public ReadOnlySpan<byte> ConfirmBytes => Confirm.AsSpan(0, ConfirmLength);

        public void UpToCommit()
        {
            HelloLength = Client.WriteHello(Hello);
            Assert.Equal(PairStep.Continue, Host.OnHello(HelloBytes, Commit, out CommitLength));
            Assert.True(CommitLength > 0);
        }

        public void UpToNonce()
        {
            UpToCommit();
            Assert.Equal(PairStep.Continue, Client.OnCommit(CommitBytes, Nonce, out NonceLength));
            Assert.True(NonceLength > 0);
        }

        public void UpToReveal()
        {
            UpToNonce();
            Assert.Equal(PairStep.Continue, Host.OnNonce(NonceBytes, Reveal, out RevealLength, out HostCode));
            Assert.Equal(PairStep.Continue, Client.OnReveal(RevealBytes, out ClientCode));
        }

        public void Dispose()
        {
            Client.Dispose();
            Host.Dispose();
        }
    }

    [Fact]
    public void a7_an_honest_pairing_shows_the_same_code_and_an_identical_commit_delivered_twice_still_pairs()
    {
        using IDeviceKey clientKey = Open(new SimulatedKeyStore(11));
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(12));
        using var run = new Honest(clientKey, hostKey);
        run.UpToNonce();

        byte[] repeated = new byte[1300];
        PairStep second = run.Client.OnCommit(run.CommitBytes, repeated, out int repeatedLength);

        Assert.NotEqual(PairStep.Failed, second);
        Assert.Equal(run.NonceBytes.ToArray(), repeated.AsSpan(0, repeatedLength).ToArray());
        Assert.Equal(PairStep.Continue, run.Host.OnNonce(run.NonceBytes, run.Reveal, out run.RevealLength, out run.HostCode));
        Assert.Equal(PairStep.Continue, run.Client.OnReveal(run.RevealBytes, out run.ClientCode));
        Assert.Equal(run.HostCode, run.ClientCode);
        Assert.InRange(run.ClientCode, 0, 999_999);
        Assert.Equal(PairStep.Continue, run.Client.Confirm(run.Confirm, out run.ConfirmLength));
        Assert.Equal(PairStep.Done, run.Host.OnConfirm(run.ConfirmBytes, out PairedPeer? client));
        Assert.Equal(clientKey.Id, client!.Id);
        Assert.Equal("laptop", client.Name);
        var done = new byte[1300];
        int doneLength = run.Host.WriteDone(done);
        Assert.Equal(PairStep.Done, run.Client.OnDone(done.AsSpan(0, doneLength), out PairedPeer? host));
        Assert.Equal(hostKey.Id, host!.Id);
        Assert.Equal("studio", host.Name);
    }

    [Fact]
    public void a7_in_1000_seeded_runs_of_a_man_in_the_middle_the_two_codes_never_match()
    {
        int matches = 0;
        for (int run = 0; run < 1000; run++)
        {
            using IDeviceKey clientKey = Open(new SimulatedKeyStore(run * 4 + 1));
            using IDeviceKey hostKey = Open(new SimulatedKeyStore(run * 4 + 2));
            using IDeviceKey mitmKey = Open(new SimulatedKeyStore(run * 4 + 3));
            using var client = new PairingInitiator(clientKey, "laptop"u8.ToArray());
            using var host = new PairingResponder(hostKey, "studio"u8.ToArray());
            using var towardClient = new PairingResponder(mitmKey, "studio"u8.ToArray());
            using var towardHost = new PairingInitiator(mitmKey, "laptop"u8.ToArray());
            var buffer = new byte[1300];
            var buffer2 = new byte[1300];

            // Client side: the man in the middle answers as the host, with its own identity and ephemeral key.
            int helloLength = client.WriteHello(buffer);
            Assert.Equal(PairStep.Continue, towardClient.OnHello(buffer.AsSpan(0, helloLength), buffer2, out int commitLength));
            byte[] commitToClient = buffer2.AsSpan(0, commitLength).ToArray();
            Assert.Equal(PairStep.Continue, client.OnCommit(commitToClient, buffer, out int nonceLength));
            Assert.Equal(
                PairStep.Continue,
                towardClient.OnNonce(buffer.AsSpan(0, nonceLength), buffer2, out int revealLength, out _)
            );
            Assert.Equal(PairStep.Continue, client.OnReveal(buffer2.AsSpan(0, revealLength), out int clientCode));

            // Host side: the man in the middle plays the client, with its own identity and ephemeral key.
            int helloLength2 = towardHost.WriteHello(buffer);
            Assert.Equal(PairStep.Continue, host.OnHello(buffer.AsSpan(0, helloLength2), buffer2, out int commitLength2));
            Assert.Equal(PairStep.Continue, towardHost.OnCommit(buffer2.AsSpan(0, commitLength2), buffer, out int nonceLength2));
            Assert.Equal(
                PairStep.Continue,
                host.OnNonce(buffer.AsSpan(0, nonceLength2), buffer2, out int revealLength2, out int hostCode)
            );
            Assert.Equal(PairStep.Continue, towardHost.OnReveal(buffer2.AsSpan(0, revealLength2), out _));

            if (clientCode == hostCode)
            {
                matches++;
            }
        }

        Assert.Equal(0, matches);
    }

    [Fact]
    public void a7_a_host_nonce_that_does_not_match_its_commitment_fails_the_pairing_on_the_client()
    {
        using IDeviceKey clientKey = Open(new SimulatedKeyStore(21));
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(22));
        using var run = new Honest(clientKey, hostKey);
        run.UpToNonce();
        Assert.Equal(PairStep.Continue, run.Host.OnNonce(run.NonceBytes, run.Reveal, out run.RevealLength, out _));
        Assert.Equal(20 + 32, run.RevealLength);
        run.Reveal[20 + 5] ^= 0x01;

        PairStep step = run.Client.OnReveal(run.RevealBytes, out _);

        Assert.Equal(PairStep.Failed, step);
        Assert.Equal(PairStep.Failed, run.Client.Confirm(run.Confirm, out _));
    }

    [Fact]
    public void a7_a_second_different_pair_commit_after_the_pair_nonce_fails_the_pairing_on_the_client()
    {
        using IDeviceKey clientKey = Open(new SimulatedKeyStore(31));
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(32));
        using IDeviceKey mitmKey = Open(new SimulatedKeyStore(33));
        using var run = new Honest(clientKey, hostKey);
        run.UpToNonce();
        using var mitm = new PairingResponder(mitmKey, "studio"u8.ToArray());
        var second = new byte[1300];
        Assert.Equal(PairStep.Continue, mitm.OnHello(run.HelloBytes, second, out int secondLength));
        Assert.False(second.AsSpan(0, secondLength).SequenceEqual(run.CommitBytes));

        PairStep step = run.Client.OnCommit(second.AsSpan(0, secondLength), new byte[1300], out _);

        Assert.Equal(PairStep.Failed, step);
        Assert.Equal(PairStep.Failed, run.Client.OnReveal(run.RevealBytes, out _));
    }

    // ---- A10 ----------------------------------------------------------------------------------------------------

    private sealed class SplitKey(IDeviceKey advertised, IDeviceKey signer) : IDeviceKey
    {
        public DeviceId Id => advertised.Id;

        public ReadOnlyMemory<byte> PublicKey => advertised.PublicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature) => signer.Sign(content, signature);

        public void Dispose() { }
    }

    private sealed class FixedPublicKey(IDeviceKey signer, byte[] publicKey) : IDeviceKey
    {
        public DeviceId Id => DeviceId.FromPublicKey(publicKey);

        public ReadOnlyMemory<byte> PublicKey => publicKey;

        public KeyStoreStatus Sign(ReadOnlySpan<byte> content, Span<byte> signature) => signer.Sign(content, signature);

        public void Dispose() { }
    }

    [Fact]
    public void a10_a_pair_hello_whose_identity_key_equals_the_hosts_own_fails_the_pairing()
    {
        using IDeviceKey shared = Open(new SimulatedKeyStore(41));
        using var run = new Honest(shared, shared);
        run.HelloLength = run.Client.WriteHello(run.Hello);

        PairStep step = run.Host.OnHello(run.HelloBytes, run.Commit, out int length);

        Assert.Equal(PairStep.Failed, step);
        Assert.Equal(0, length);
        Assert.Null(run.Host.Client);
        Assert.Equal(PairStep.Failed, run.Host.OnNonce(new byte[52], new byte[1300], out _, out _));
    }

    [Fact]
    public void a10_a_pair_confirm_whose_signature_does_not_verify_fails_and_pairs_nothing()
    {
        using IDeviceKey real = Open(new SimulatedKeyStore(51));
        using IDeviceKey impostor = Open(new SimulatedKeyStore(52));
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(53));
        using var forged = new SplitKey(real, impostor);
        using var run = new Honest(forged, hostKey);
        run.UpToReveal();
        Assert.Equal(PairStep.Continue, run.Client.Confirm(run.Confirm, out run.ConfirmLength));

        PairStep step = run.Host.OnConfirm(run.ConfirmBytes, out PairedPeer? client);

        Assert.Equal(PairStep.Failed, step);
        Assert.Null(client);
        Assert.Throws<InvalidOperationException>(() => run.Host.WriteDone(new byte[1300]));
    }

    // ---- A11 ----------------------------------------------------------------------------------------------------

    private static byte[] BadPoint()
    {
        var point = new byte[65];
        point[0] = 0x04;
        for (int i = 1; i < point.Length; i++)
        {
            point[i] = (byte)(i * 5 + 3);
        }

        return point;
    }

    [Fact]
    public void a11_a_pair_hello_with_an_ephemeral_key_that_is_not_a_point_on_p256_is_refused_without_an_exception()
    {
        using IDeviceKey clientKey = Open(new SimulatedKeyStore(61));
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(62));
        var hello = new byte[1300];
        int length = SecureWriter.WritePairHello(hello, new byte[16], clientKey.PublicKey.Span, BadPoint(), "laptop"u8);
        using var host = new PairingResponder(hostKey, "studio"u8.ToArray());
        var commit = new byte[1300];

        PairStep step = host.OnHello(hello.AsSpan(0, length), commit, out int commitLength);

        Assert.NotEqual(PairStep.Repeat, step);
        Assert.Equal(0, commitLength);
        Assert.Null(host.Client);
    }

    [Fact]
    public void a11_a_pair_commit_with_an_ephemeral_key_that_is_not_a_point_on_p256_fails_on_the_client()
    {
        using IDeviceKey clientKey = Open(new SimulatedKeyStore(63));
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(64));
        using var client = new PairingInitiator(clientKey, "laptop"u8.ToArray());
        var hello = new byte[1300];
        client.WriteHello(hello);
        var commit = new byte[400];
        int length = SecureWriter.WritePairCommit(
            commit,
            hello.AsSpan(4, 16),
            hostKey.PublicKey.Span,
            BadPoint(),
            "studio"u8,
            new byte[32]
        );

        PairStep step = client.OnCommit(commit.AsSpan(0, length), new byte[1300], out int nonceLength);

        Assert.NotEqual(PairStep.Repeat, step);
        Assert.Equal(0, nonceLength);
    }

    [Fact]
    public void a11_an_identity_key_without_the_p256_prefix_or_off_the_curve_is_refused_in_pairing()
    {
        using IDeviceKey real = Open(new SimulatedKeyStore(65));
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(66));
        byte[] noPrefix = real.PublicKey.ToArray();
        noPrefix[3] ^= 0x01;
        byte[] offCurve = real.PublicKey.ToArray();
        for (int i = 27; i < offCurve.Length; i++)
        {
            offCurve[i] = (byte)(i * 5 + 3);
        }

        foreach (byte[] identity in new[] { noPrefix, offCurve })
        {
            var hello = new byte[1300];
            using IDeviceKey ephemeralOwner = Open(new SimulatedKeyStore(67));
            using var good = new PairingInitiator(ephemeralOwner, "laptop"u8.ToArray());
            var goodHello = new byte[1300];
            good.WriteHello(goodHello);
            int length = SecureWriter.WritePairHello(
                hello,
                goodHello.AsSpan(4, 16),
                identity,
                goodHello.AsSpan(4 + 16 + 91, 65),
                "laptop"u8
            );
            using var host = new PairingResponder(hostKey, "studio"u8.ToArray());

            PairStep step = host.OnHello(hello.AsSpan(0, length), new byte[1300], out int commitLength);

            Assert.NotEqual(PairStep.Repeat, step);
            Assert.Equal(0, commitLength);
            Assert.Null(host.Client);
        }
    }

    [Fact]
    public void a11_a_client_hello_with_an_ephemeral_key_that_is_not_a_point_on_p256_fails_the_handshake()
    {
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(71));
        var clientHello = new byte[1300];
        int length = SecureWriter.WriteClientHello(clientHello, [1], new byte[32], BadPoint(), []);
        var hostHello = new byte[1300];

        HandshakeStatus status = HostHandshake.Start(
            hostKey,
            clientHello.AsSpan(0, length),
            1234,
            hostHello,
            out int hostHelloLength,
            out HostHandshake? pending
        );

        Assert.NotEqual(HandshakeStatus.Ok, status);
        Assert.Equal(0, hostHelloLength);
        Assert.Null(pending);
    }

    [Fact]
    public void a11_a_host_hello_with_an_ephemeral_key_that_is_not_a_point_on_p256_fails_the_handshake()
    {
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(72));
        using IDeviceKey clientKey = Open(new SimulatedKeyStore(73));
        using var client = new ClientHandshake(clientKey, hostKey.PublicKey);
        var clientHello = new byte[1300];
        int clientHelloLength = client.WriteClientHello(clientHello, []);
        var hostHello = new byte[1300];
        Assert.Equal(
            HandshakeStatus.Ok,
            HostHandshake.Start(
                hostKey,
                clientHello.AsSpan(0, clientHelloLength),
                99,
                hostHello,
                out int length,
                out HostHandshake? pending
            )
        );
        using (pending)
        {
            // header 4, connection id 4, suite 1, host random 32, then the ephemeral key.
            BadPoint().CopyTo(hostHello, 4 + 4 + 1 + 32);

            HostHelloResult result = client.OnHostHello(hostHello.AsSpan(0, length), new byte[1300], out int finishLength, out _);

            Assert.NotEqual(HostHelloResult.Accepted, result);
            Assert.Equal(0, finishLength);
        }
    }

    [Theory]
    [InlineData("no prefix")]
    [InlineData("off the curve")]
    public void a11_a_client_finish_with_an_invalid_identity_key_fails_the_handshake(string kind)
    {
        using IDeviceKey hostKey = Open(new SimulatedKeyStore(74));
        using IDeviceKey signer = Open(new SimulatedKeyStore(75));
        byte[] identity = signer.PublicKey.ToArray();
        if (kind == "no prefix")
        {
            identity[5] ^= 0x01;
        }
        else
        {
            for (int i = 27; i < identity.Length; i++)
            {
                identity[i] = (byte)(i * 5 + 3);
            }
        }

        using var clientKey = new FixedPublicKey(signer, identity);
        using var client = new ClientHandshake(clientKey, hostKey.PublicKey);
        var clientHello = new byte[1300];
        int clientHelloLength = client.WriteClientHello(clientHello, []);
        var hostHello = new byte[1300];
        Assert.Equal(
            HandshakeStatus.Ok,
            HostHandshake.Start(
                hostKey,
                clientHello.AsSpan(0, clientHelloLength),
                77,
                hostHello,
                out int length,
                out HostHandshake? pending
            )
        );
        using (pending)
        {
            var finish = new byte[1300];
            HostHelloResult result = client.OnHostHello(hostHello.AsSpan(0, length), finish, out int finishLength, out _);
            Assert.Equal(HostHelloResult.Accepted, result);

            HandshakeStatus status = pending!.Finish(finish.AsSpan(0, finishLength), out _);

            Assert.NotEqual(HandshakeStatus.Ok, status);
        }
    }

    [Theory]
    [InlineData("no prefix")]
    [InlineData("off the curve")]
    public void a11_a_host_hello_with_an_invalid_identity_key_fails_the_handshake(string kind)
    {
        using IDeviceKey signer = Open(new SimulatedKeyStore(76));
        using IDeviceKey clientKey = Open(new SimulatedKeyStore(77));
        byte[] identity = signer.PublicKey.ToArray();
        if (kind == "no prefix")
        {
            identity[5] ^= 0x01;
        }
        else
        {
            for (int i = 27; i < identity.Length; i++)
            {
                identity[i] = (byte)(i * 5 + 3);
            }
        }

        using var hostKey = new FixedPublicKey(signer, identity);
        using var client = new ClientHandshake(clientKey, identity);
        var clientHello = new byte[1300];
        int clientHelloLength = client.WriteClientHello(clientHello, []);
        var hostHello = new byte[1300];
        HandshakeStatus started = HostHandshake.Start(
            hostKey,
            clientHello.AsSpan(0, clientHelloLength),
            78,
            hostHello,
            out int length,
            out HostHandshake? pending
        );
        using (pending)
        {
            if (started != HandshakeStatus.Ok)
            {
                return;
            }

            HostHelloResult result = client.OnHostHello(hostHello.AsSpan(0, length), new byte[1300], out int finishLength, out _);

            Assert.NotEqual(HostHelloResult.Accepted, result);
            Assert.Equal(0, finishLength);
        }
    }

    // ---- A17, A18 -----------------------------------------------------------------------------------------------

    private const ulong EpochLength = 1UL << 22;

    private static byte[] Expand(byte[] secret, string label, int length) =>
        HKDF.Expand(HashAlgorithmName.SHA256, secret, length, Encoding.ASCII.GetBytes(label));

    // Opens a sealed datagram with keys derived here from the spec's key schedule, for the packet's own epoch.
    private static byte[] OpenIndependently(byte[] epochZero, byte[] datagram)
    {
        ulong packetNumber = BinaryPrimitives.ReadUInt64BigEndian(datagram.AsSpan(8, 8));
        byte[] secret = epochZero;
        for (ulong e = 0; e < packetNumber / EpochLength; e++)
        {
            secret = Expand(secret, "doment v1 update", 32);
        }

        byte[] key = Expand(secret, "doment v1 key", 32);
        byte[] nonce = Expand(secret, "doment v1 iv", 12);
        var counter = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(counter, packetNumber);
        for (int i = 0; i < 8; i++)
        {
            nonce[4 + i] ^= counter[i];
        }

        using var aes = new AesGcm(key, 16);
        var plaintext = new byte[datagram.Length - 32];
        aes.Decrypt(
            nonce,
            datagram.AsSpan(16, plaintext.Length),
            datagram.AsSpan(datagram.Length - 16, 16),
            plaintext,
            datagram.AsSpan(0, 16)
        );
        return plaintext;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void a17_a_stream_started_10_packets_before_an_epoch_boundary_crosses_it_and_uses_the_next_key(int direction)
    {
        byte[] secret = SHA256.HashData(Encoding.ASCII.GetBytes("direction " + direction));
        RecordDirection send = RecordDirection.Create(secret, EpochLength - 10);
        using RecordSealer sealer = send.NewSealer();
        using var opener = new RecordOpener(secret);
        var datagram = new byte[SecureLimits.MaxDatagram];
        var plaintext = new byte[SecureLimits.MaxDatagram];

        for (int i = 0; i < 30; i++)
        {
            byte[] message = Encoding.ASCII.GetBytes($"packet {i}");
            int length = sealer.Seal(0xAABBCCDD, message, datagram);
            byte[] sent = datagram.AsSpan(0, length).ToArray();
            Assert.Equal(EpochLength - 10 + (ulong)i, BinaryPrimitives.ReadUInt64BigEndian(sent.AsSpan(8, 8)));
            Assert.Equal(message, OpenIndependently(secret, sent));

            Assert.Equal(OpenStatus.Opened, opener.Open(sent, plaintext, out int plaintextLength));
            Assert.Equal(message, plaintext.AsSpan(0, plaintextLength).ToArray());
            Assert.Equal(OpenStatus.Replayed, opener.Open(sent, plaintext, out _));
        }
    }

    [Fact]
    public void a17_two_threads_sealing_in_one_direction_across_the_boundary_have_every_packet_opened_once()
    {
        byte[] secret = SHA256.HashData("two threads"u8);
        RecordDirection send = RecordDirection.Create(secret, EpochLength - 10);
        var sent = new List<byte[]>[2] { [], [] };
        using var barrier = new Barrier(2);
        Thread[] threads =
        [
            .. Enumerable
                .Range(0, 2)
                .Select(t => new Thread(() =>
                {
                    using RecordSealer sealer = send.NewSealer();
                    var buffer = new byte[SecureLimits.MaxDatagram];
                    barrier.SignalAndWait();
                    for (int i = 0; i < 30; i++)
                    {
                        int length = sealer.Seal(7, Encoding.ASCII.GetBytes($"thread {t} packet {i}"), buffer);
                        sent[t].Add(buffer.AsSpan(0, length).ToArray());
                    }
                })),
        ];
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        List<byte[]> all = [.. sent[0], .. sent[1]];
        var numbers = all.Select(d => BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(8, 8))).Order().ToArray();
        Assert.Equal(Enumerable.Range(0, 60).Select(i => EpochLength - 10 + (ulong)i), numbers);
        Assert.Contains(numbers, n => n < EpochLength);
        Assert.Contains(numbers, n => n >= EpochLength);
        using var opener = new RecordOpener(secret);
        var plaintext = new byte[SecureLimits.MaxDatagram];
        foreach (byte[] datagram in all)
        {
            Assert.Equal(OpenStatus.Opened, opener.Open(datagram, plaintext, out int length));
            Assert.Equal(OpenIndependently(secret, datagram), plaintext.AsSpan(0, length).ToArray());
        }

        foreach (byte[] datagram in all.Skip(40))
        {
            Assert.Equal(OpenStatus.Replayed, opener.Open(datagram, plaintext, out _));
        }
    }

    [Fact]
    public void a18_two_threads_sealing_in_one_direction_never_produce_the_same_packet_number_in_1000000_seals()
    {
        const int PerThread = 500_000;
        byte[] secret = SHA256.HashData("a18"u8);
        RecordDirection send = RecordDirection.Create(secret);
        var numbers = new ulong[2][] { new ulong[PerThread], new ulong[PerThread] };
        using var barrier = new Barrier(2);
        Thread[] threads =
        [
            .. Enumerable
                .Range(0, 2)
                .Select(t => new Thread(() =>
                {
                    using RecordSealer sealer = send.NewSealer();
                    var buffer = new byte[SecureLimits.MaxDatagram];
                    byte[] message = new byte[32];
                    barrier.SignalAndWait();
                    for (int i = 0; i < PerThread; i++)
                    {
                        sealer.Seal(1, message, buffer);
                        numbers[t][i] = BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(8, 8));
                    }
                })),
        ];
        foreach (Thread thread in threads)
        {
            thread.Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        var seen = new bool[2 * PerThread];
        foreach (ulong[] thread in numbers)
        {
            foreach (ulong number in thread)
            {
                Assert.True(number < 2 * PerThread, $"packet number {number} outside the 1,000,000 sealed");
                Assert.False(seen[number], $"packet number {number} was produced twice");
                seen[number] = true;
            }
        }
    }
}
