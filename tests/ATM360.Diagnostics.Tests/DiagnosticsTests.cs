using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Atm360.Diagnostics;
using Atm360.RemoteOperations;

namespace Atm360.Diagnostics.Tests;

public class RedactionTests
{
    [Theory]
    [InlineData("card 4111 1111 1111 1111 seen")]
    [InlineData("pan=4111-1111-1111-1111;")]
    [InlineData("5500000000000004")]
    public void Card_numbers_that_pass_the_luhn_check_are_masked(string text)
    {
        var s = Redactor.Scrub(text, out var n);
        Assert.Equal(1, n);
        Assert.DoesNotContain("1111", s.Replace("[REDACTED]", string.Empty));
    }

    [Fact]
    public void Ordinary_long_numbers_are_kept()
    {
        Assert.Equal("serial 1234567890123456 ok", Redactor.Scrub("serial 1234567890123456 ok"));   // fails Luhn
        Assert.Equal("ticket 20260601120000", Redactor.Scrub("ticket 20260601120000"));
    }

    [Theory]
    [InlineData("password=hunter2", "hunter2")]
    [InlineData("Authorization: Bearer abcdefghijklmnop12345", "abcdefghijklmnop12345")]
    [InlineData("Server=x;Database=y;Pwd=Sup3rS3cret;Encrypt=True", "Sup3rS3cret")]
    [InlineData("{\"token\": \"abc.def.ghi\"}", "abc.def.ghi")]
    [InlineData("PIN 1234", "1234")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nMIIabc\n-----END PRIVATE KEY-----", "MIIabc")]
    public void Secrets_are_masked(string text, string secret) => Assert.DoesNotContain(secret, Redactor.Scrub(text));

    [Theory]
    [InlineData("journal.log", false)]
    [InlineData("EJ_20260601.txt", false)]
    [InlineData("cardreader.log", false)]
    [InlineData("pinpad-trace.log", false)]
    [InlineData("transactions.log", false)]
    [InlineData("CashDispense.log", false)]
    [InlineData("keys.pem", false)]
    [InlineData("server.pfx", false)]
    [InlineData("crash.dmp", false)]
    [InlineData("atm360-agent-20260601.log", true)]
    [InlineData("xfs-trace.log", true)]
    [InlineData("network.log", true)]
    public void Journals_card_pin_key_and_dump_files_are_never_collectable(string name, bool ok) => Assert.Equal(ok, LogFileGuard.IsCollectable(name));
}

public class FileSourceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("atm360-diag").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task Only_recent_collectable_text_files_are_read_and_secrets_are_masked()
    {
        File.WriteAllText(Path.Combine(_dir, "agent.log"), "start\npassword=hunter2\nend\n");
        File.WriteAllText(Path.Combine(_dir, "journal.log"), "4111111111111111");
        File.WriteAllBytes(Path.Combine(_dir, "binary.log"), [1, 2, 0, 3]);
        var old = Path.Combine(_dir, "old.log");
        File.WriteAllText(old, "old");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));
        var src = new FileLogSource("Atm360", [_dir], ["*.log"]);
        var r = await src.CollectAsync(new LogQuery(DateTimeOffset.UtcNow.AddHours(-1), 1_000_000), default);
        var f = Assert.Single(r.Files);
        Assert.Equal("Atm360/agent.log", f.Name);
        Assert.DoesNotContain("hunter2", Encoding.UTF8.GetString(f.Content));
        Assert.Equal(1, r.Redactions);
        Assert.Contains(r.Notes, n => n.Contains("not collected"));
        Assert.Contains(r.Notes, n => n.Contains("binary"));
    }

    [Fact]
    public async Task Large_files_are_cut_to_their_end_within_the_size_limit()
    {
        File.WriteAllText(Path.Combine(_dir, "big.log"), new string('a', 5000) + "TAIL");
        var r = await new FileLogSource("Xfs", [_dir], ["*.log"]).CollectAsync(new LogQuery(DateTimeOffset.UtcNow.AddHours(-1), 100), default);
        var f = Assert.Single(r.Files);
        Assert.Equal(100, f.Content.Length);
        Assert.True(f.Truncated);
        Assert.EndsWith("TAIL", Encoding.UTF8.GetString(f.Content));
    }

    [Fact]
    public async Task A_missing_directory_is_reported_not_fatal()
    {
        var r = await new FileLogSource("Vendor", [Path.Combine(_dir, "nope")], ["*.log"]).CollectAsync(new LogQuery(DateTimeOffset.UtcNow.AddHours(-1), 100), default);
        Assert.Empty(r.Files);
        Assert.Single(r.Notes);
    }
}

public class BundleTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private static BuiltBundle Build(params BundleFile[] files) => BundleBuilder.Build("ATM001", Guid.NewGuid(), Guid.NewGuid(), "logs", Now, files, 0, 10_000_000);

    [Fact]
    public void A_bundle_lists_every_file_with_its_hash_and_verifies()
    {
        var b = Build(new("logs/a.log", "hello"u8.ToArray(), "log"), new("report.json", "{}"u8.ToArray(), "report"));
        Assert.Equal(2, b.Manifest.Files.Count);
        Assert.Equal(Convert.ToHexString(SHA256.HashData("hello"u8)).ToLowerInvariant(), b.Manifest.Files[0].Sha256);
        Assert.Empty(BundleBuilder.Verify(b.Zip));
    }

    [Fact]
    public void A_changed_added_or_missing_file_is_detected()
    {
        var b = Build(new("a.log", "hello"u8.ToArray(), "log"), new("b.log", "world"u8.ToArray(), "log"));
        var changed = Rewrite(b.Zip, z => { z.GetEntry("a.log")!.Delete(); using var s = z.CreateEntry("a.log").Open(); s.Write("HELLO"u8); });
        Assert.Contains(BundleBuilder.Verify(changed), p => p.Contains("a.log") && p.Contains("hash"));
        var added = Rewrite(b.Zip, z => { using var s = z.CreateEntry("extra.exe").Open(); s.Write("x"u8); });
        Assert.Contains(BundleBuilder.Verify(added), p => p.Contains("extra.exe"));
        var missing = Rewrite(b.Zip, z => z.GetEntry("b.log")!.Delete());
        Assert.Contains(BundleBuilder.Verify(missing), p => p.Contains("missing"));
        Assert.NotEmpty(BundleBuilder.Verify("not a zip"u8.ToArray()));
    }

    [Fact]
    public void Entry_names_are_made_safe_and_unique_and_the_size_limit_holds()
    {
        var b = Build(new("../../Windows/evil.dll", [1], "x"), new("C:\\a\\b.log", [1], "x"), new("same.log", [1], "x"), new("same.log", [2], "x"));
        var names = b.Manifest.Files.Select(f => f.Path).ToList();
        Assert.All(names, n => { Assert.DoesNotContain("..", n); Assert.DoesNotContain(":", n); });
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Throws<InvalidOperationException>(() => BundleBuilder.Build("T", Guid.NewGuid(), Guid.NewGuid(), "k", Now, [new BundleFile("a", new byte[100], "x")], 0, 50));
    }

    [Fact]
    public void A_zip_bomb_is_refused_by_the_verifier()
    {
        var b = Build(new BundleFile("big.log", new byte[5_000_000], "log"));
        Assert.Contains(BundleBuilder.Verify(b.Zip, 1_000_000), p => p.Contains("expands"));
    }

    private static byte[] Rewrite(byte[] zip, Action<ZipArchive> edit)
    {
        var ms = new MemoryStream();
        ms.Write(zip);
        ms.Position = 0;
        using (var z = new ZipArchive(ms, ZipArchiveMode.Update, true))
        {
            edit(z);
        }

        return ms.ToArray();
    }
}

public class SigningTests
{
    private static X509Certificate2 Rsa(string cn = "CN=ATM001")
    {
        using var k = RSA.Create(2048);
        return new CertificateRequest(cn, k, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 Ec()
    {
        using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new CertificateRequest("CN=ATM002", k, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    [Fact]
    public void A_signature_proves_which_certificate_signed_which_bundle()
    {
        foreach (var cert in new[] { Rsa(), Ec() })
        {
            var sha = Convert.ToHexString(SHA256.HashData("bundle"u8)).ToLowerInvariant();
            var sig = PackageSigner.Sign(sha, cert);
            Assert.True(PackageSigner.Verify(sig, sha, cert));
            Assert.False(PackageSigner.Verify(sig, Convert.ToHexString(SHA256.HashData("other"u8)).ToLowerInvariant(), cert));
            using var other = Rsa("CN=ATM009");
            Assert.False(PackageSigner.Verify(sig, sha, other));
            Assert.False(PackageSigner.Verify(sig with { Value = "!!!" }, sha, cert));
            Assert.False(PackageSigner.Verify(sig with { Algorithm = "none" }, sha, cert));
        }
    }

    [Fact]
    public void Encryption_round_trips_and_detects_tampering_and_wrong_keys()
    {
        using var server = RSA.Create(2048);
        using var other = RSA.Create(2048);
        var plain = RandomNumberGenerator.GetBytes(5000);
        var enc = BundleProtector.Protect(plain, server);
        Assert.NotEqual(plain, enc[^5000..]);
        Assert.Equal(plain, BundleProtector.Unprotect(enc, server));
        Assert.ThrowsAny<CryptographicException>(() => BundleProtector.Unprotect(enc, other));
        var bad = (byte[])enc.Clone();
        bad[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => BundleProtector.Unprotect(bad, server));
        Assert.ThrowsAny<CryptographicException>(() => BundleProtector.Unprotect([1, 2, 3], server));
    }
}

public class CustodyAndRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_chain_of_custody_detects_edits_removals_and_a_swapped_bundle()
    {
        IReadOnlyList<CustodyEntry> c = [];
        c = CustodyChain.Append(c, Now, CustodyEvent.Collected, "agent", "aa", null);
        c = CustodyChain.Append(c, Now, CustodyEvent.Uploaded, "agent", "aa", null);
        c = CustodyChain.Append(c, Now, CustodyEvent.Received, "server", "aa", null);
        Assert.Null(CustodyChain.FirstBroken(c));
        Assert.Equal(2, CustodyChain.FirstBroken([c[0], c[1] with { Actor = "mallory" }, c[2]]));
        Assert.Equal(3, CustodyChain.FirstBroken([c[0], c[2]]));
        Assert.Equal(3, CustodyChain.FirstBroken([c[0], c[1], CustodyChain.Append(c.Take(2).ToList(), Now, CustodyEvent.Received, "server", "bb", null)[2]]));
    }

    [Fact]
    public void Retention_deletes_the_old_the_surplus_and_the_oversize_but_never_a_legal_hold()
    {
        var p = new RetentionPolicy(TimeSpan.FromDays(30), 2, 250);
        var b = new[]
        {
            new StoredBundleInfo("old", "A", Now.AddDays(-40), 100, false),
            new StoredBundleInfo("oldHold", "A", Now.AddDays(-400), 100, true),
            new StoredBundleInfo("a1", "A", Now.AddDays(-5), 100, false),
            new StoredBundleInfo("a2", "A", Now.AddDays(-4), 100, false),
            new StoredBundleInfo("a3", "A", Now.AddDays(-3), 100, false),
            new StoredBundleInfo("b1", "B", Now.AddDays(-2), 100, false),
        };
        var ids = p.SelectForDeletion(b, Now).Select(x => x.Id).ToHashSet();
        Assert.Contains("old", ids);
        Assert.DoesNotContain("oldHold", ids);
        Assert.Contains("a1", ids);   // third newest for A: over the count limit
        // after that the total is 400 bytes against a 250 limit, so the oldest non-held bundles go until it fits
        Assert.Equal(new HashSet<string> { "old", "a1", "a2", "a3" }, ids);
    }
}

public class ReportTests
{
    private static DiagnosticReport Sample(string evil = "x") => new("Test", "ATM001", Guid.NewGuid(), DateTimeOffset.UtcNow,
        [new ReportSection("S", [new("k", evil)], ["a", "b"], [["1", evil], ["2", "y"]])], ["note"]);

    [Fact]
    public void Html_encodes_everything_and_has_no_script()
    {
        var html = Encoding.UTF8.GetString(ReportWriter.ToHtml(Sample("<script>alert(1)</script>")));
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("Content-Security-Policy", html);
    }

    [Fact]
    public void Pdf_is_a_well_formed_document_even_with_awkward_text()
    {
        var pdf = ReportWriter.ToPdf(Sample("(unbalanced \\ ünïcode"));
        var text = Encoding.Latin1.GetString(pdf);
        Assert.StartsWith("%PDF-1.4", text);
        Assert.EndsWith("%%EOF\n", text);
        Assert.Contains("/Type /Catalog", text);
        Assert.Contains("\\(unbalanced", text);
        // xref offsets point at the objects they claim to
        var xref = text.LastIndexOf("xref\n", StringComparison.Ordinal);
        var firstOffset = int.Parse(text.Split('\n').SkipWhile(l => l != "xref").Skip(3).First()[..10], System.Globalization.CultureInfo.InvariantCulture);
        Assert.StartsWith("1 0 obj", text[firstOffset..]);
        Assert.True(xref > 0);
    }

    [Fact]
    public void A_long_report_gets_more_than_one_page()
    {
        var rows = Enumerable.Range(0, 2000).Select(i => (IReadOnlyList<string>)[i.ToString(System.Globalization.CultureInfo.InvariantCulture)]).ToList();
        var r = new DiagnosticReport("Big", "T", Guid.NewGuid(), DateTimeOffset.UtcNow, [new ReportSection("S", Enumerable.Range(0, 200).Select(i => new KeyValuePair<string, string>("k" + i, "v")).ToList(), null, rows)], []);
        var text = Encoding.Latin1.GetString(ReportWriter.ToPdf(r, 25));
        Assert.True(text.Split("/Type /Page /Parent").Length - 1 >= 4);
    }
}

public class HandlerTests
{
    private sealed class CaptureSink : IBundleSink
    {
        public List<OutboundBundle> Got { get; } = [];

        public Task PublishAsync(OutboundBundle b, CancellationToken ct)
        {
            Got.Add(b);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeNet : INetworkProbe
    {
        public Task<ProbeResult> PingAsync(string host, CancellationToken ct) => Task.FromResult(new ProbeResult("ping", host, true, 3, null));

        public Task<ProbeResult> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new ProbeResult("dns", host, true, 1, "10.0.0.1"));

        public Task<ProbeResult> TcpAsync(string host, int port, CancellationToken ct) => Task.FromResult(new ProbeResult("tcp", $"{host}:{port}", false, 3000, "timeout"));
    }

    private sealed class FakeLog(string name, string text) : ILogSource
    {
        public string SourceName => name;

        public Task<SourceResult> CollectAsync(LogQuery q, CancellationToken ct) =>
            Task.FromResult(new SourceResult([new CollectedLog($"{name}/x.log", Encoding.UTF8.GetBytes(text), false)], 0, []));
    }

    private static (DiagnosticsContext Ctx, CaptureSink Sink) Make(X509Certificate2? cert = null, RSA? recipient = null)
    {
        var sink = new CaptureSink();
        return (new DiagnosticsContext
        {
            TerminalId = "ATM001",
            Sink = sink,
            Network = new FakeNet(),
            NetworkTargets = ["atm360.bank.local:443"],
            LogSources = [new FakeLog("Atm360", "agent started"), new FakeLog("Xfs", "xfs ok"), new FakeLog("WindowsApplication", "app"), new FakeLog("WindowsSystem", "sys")],
            Certificate = () => cert,
            RecipientKey = recipient,
        }, sink);
    }

    private static HandlerContext H(params (string, string)[] p) => new(Guid.NewGuid(), Guid.NewGuid(), "ATM001", p.ToDictionary(x => x.Item1, x => x.Item2));

    [Fact]
    public void Every_handler_is_accepted_by_the_registry_so_none_trips_the_guard_or_the_catalogue()
    {
        var (ctx, _) = Make();
        var reg = new CommandHandlerRegistry(CommandCatalogue.Default, DiagnosticsHandlers.Create(ctx));
        Assert.Equal(13, reg.Types.Count);
        Assert.All(reg.Types, t => Assert.Equal(RiskLevel.Level1, CommandCatalogue.Default.Find(t)!.Level));   // collection only
    }

    [Fact]
    public async Task Log_collection_produces_a_signed_verifiable_bundle_with_custody()
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=ATM001", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var (ctx, sink) = Make(cert);
        var r = await new LogsCollectHandler(ctx).HandleAsync(H(("source", "Atm360")), default);
        Assert.True(r.Success, r.Error);
        var b = Assert.Single(sink.Got);
        Assert.Equal("application/zip", b.ContentType);
        Assert.Empty(BundleBuilder.Verify(b.Content));
        Assert.True(PackageSigner.Verify(b.Signature!, b.Sha256, cert));
        Assert.Equal([CustodyEvent.Collected, CustodyEvent.Signed], b.Custody.Select(c => c.Event));
        Assert.Null(CustodyChain.FirstBroken(b.Custody));
    }

    [Fact]
    public async Task A_source_that_is_not_configured_fails_cleanly()
    {
        var (ctx, sink) = Make();
        var r = await new LogsCollectHandler(ctx).HandleAsync(H(("source", "Vendor")), default);
        Assert.False(r.Success);
        Assert.Empty(sink.Got);
    }

    [Theory]
    [InlineData("json", "application/json")]
    [InlineData("html", "text/html")]
    [InlineData("zip", "application/zip")]
    public async Task Snapshots_come_out_in_the_requested_format(string format, string type)
    {
        var (ctx, sink) = Make();
        var r = await new SnapshotHandler(ctx, "health.snapshot", "health").HandleAsync(H(("format", format)), default);
        Assert.True(r.Success, r.Error);
        Assert.Equal(type, sink.Got[0].ContentType);
    }

    [Fact]
    public async Task Network_diagnostics_probe_only_the_configured_targets()
    {
        var (ctx, sink) = Make();
        await new NetworkDiagnosticsHandler(ctx).HandleAsync(H(("format", "json")), default);
        var json = Encoding.UTF8.GetString(sink.Got[0].Content);
        Assert.Contains("atm360.bank.local", json);
        Assert.Contains("FAILED", json);
    }

    [Fact]
    public async Task The_evidence_bundle_has_the_expected_parts_and_an_encrypted_copy_opens_only_with_the_server_key()
    {
        using var server = RSA.Create(2048);
        var (ctx, sink) = Make(recipient: server);
        var r = await new EvidenceCollectHandler(ctx).HandleAsync(H(), default);
        Assert.True(r.Success, r.Error);
        var b = sink.Got[0];
        Assert.True(b.Encrypted);
        Assert.EndsWith(".zip.enc", b.FileName);
        var zip = BundleProtector.Unprotect(b.Content, server);
        Assert.Empty(BundleBuilder.Verify(zip));
        using var z = new ZipArchive(new MemoryStream(zip));
        var names = z.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("report.json", names);
        Assert.Contains("report.html", names);
        Assert.Contains("summary.pdf", names);
        Assert.Contains("manifest.json", names);
        Assert.Contains(names, n => n.StartsWith("logs/Atm360/", StringComparison.Ordinal));
        Assert.Contains(names, n => n.StartsWith("logs/Xfs/", StringComparison.Ordinal));
    }
}
