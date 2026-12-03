using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Doment.Bench.Tests;

/// <summary>
/// Acceptance tests of the network test bench spec, one per statement of its Acceptance section tagged test, named
/// a&lt;n&gt;_words after the statement's number. They drive <c>doment-bench run</c> through its command line and read
/// the files it writes.
/// </summary>
[Collection("EndToEnd")]
public sealed class NetworkTestBenchAcceptance : IDisposable
{
    private readonly List<AccRun> _runs = [];
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var run in _runs)
        {
            run.Dispose();
        }
        foreach (string dir in _dirs)
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private AccRun Go(
        object scenario,
        string[]? provoked = null,
        string[]? args = null,
        Dictionary<string, string?>? env = null,
        int timeoutSeconds = 90,
        bool ignoreInterrupts = false,
        Action<AccRun, RunningBench>? during = null,
        bool precreateOut = false
    )
    {
        var run = AccRun.Execute(
            scenario,
            provoked ?? [],
            args ?? [],
            env,
            timeoutSeconds,
            ignoreInterrupts,
            during,
            precreateOut
        );
        _runs.Add(run);
        return run;
    }

    private string TempDir()
    {
        string dir = Directory.CreateTempSubdirectory("acc-").FullName;
        _dirs.Add(dir);
        return dir;
    }

    // ---------------------------------------------------------------------------------------------------------
    // Scenario builders

    private static string P(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static Dictionary<string, object?> Network(string name, string subnet) =>
        new() { ["name"] = name, ["subnet"] = subnet };

    private static Dictionary<string, object?> Profile(
        double? delayMs = null,
        double? jitterMs = null,
        double? lossPercent = null,
        long? rateKbps = null
    )
    {
        var o = new Dictionary<string, object?>();
        if (delayMs is not null)
        {
            o["delayMs"] = delayMs;
        }
        if (jitterMs is not null)
        {
            o["jitterMs"] = jitterMs;
        }
        if (lossPercent is not null)
        {
            o["lossPercent"] = lossPercent;
        }
        if (rateKbps is not null)
        {
            o["rateKbps"] = rateKbps;
        }
        return o;
    }

    private static Dictionary<string, object?> Node(
        string name,
        string network,
        string address,
        string[] command,
        bool wait = false,
        object? up = null,
        object? down = null,
        Dictionary<string, string>? env = null
    )
    {
        var o = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["network"] = network,
            ["address"] = address,
            ["command"] = command,
        };
        if (wait)
        {
            o["wait"] = true;
        }
        if (up is not null)
        {
            o["up"] = up;
        }
        if (down is not null)
        {
            o["down"] = down;
        }
        if (env is not null)
        {
            o["env"] = env;
        }
        return o;
    }

    private static Dictionary<string, object?> Nat(
        string name,
        string inside,
        string outside,
        string address,
        string type = "port-restricted-cone",
        string ports = "preserve",
        int? mappingTimeoutSeconds = null,
        string? mapping = null,
        string? filtering = null
    )
    {
        var o = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["inside"] = inside,
            ["outside"] = outside,
            ["address"] = address,
            ["ports"] = ports,
        };
        if (mapping is null)
        {
            o["type"] = type;
        }
        else
        {
            o["mapping"] = mapping;
            o["filtering"] = filtering;
        }
        if (mappingTimeoutSeconds is not null)
        {
            o["mappingTimeoutSeconds"] = mappingTimeoutSeconds;
        }
        return o;
    }

    private static Dictionary<string, object?> Scenario(
        object[] networks,
        object[] nodes,
        object[]? nats = null,
        int seed = 42,
        int? timeoutSeconds = null
    )
    {
        var o = new Dictionary<string, object?>
        {
            ["seed"] = seed,
            ["networks"] = networks,
            ["nodes"] = nodes,
        };
        if (nats is not null)
        {
            o["nats"] = nats;
        }
        if (timeoutSeconds is not null)
        {
            o["timeoutSeconds"] = timeoutSeconds;
        }
        return o;
    }

    private static string[] Recv(int port = 4000) => ["probe", "recv", "--port", P(port), "--out", "r.tsv"];

    private static string[] Reflect(params int[] ports) =>
        ["probe", "reflect", .. ports.SelectMany(p => new[] { "--port", P(p) })];

    private static string[] Echo(int port = 4000) => ["probe", "echo", "--port", P(port)];

    private static string[] Send(
        string[] to,
        int count,
        int intervalUs,
        int? size = null,
        int? bind = null,
        int? listenMs = null,
        int? startAfterMs = null
    )
    {
        List<string> c = ["probe", "send"];
        foreach (string t in to)
        {
            c.AddRange(["--to", t]);
        }
        c.AddRange(["--count", P(count), "--interval-us", P(intervalUs), "--out", "s.tsv"]);
        if (size is not null)
        {
            c.AddRange(["--size", P(size.Value)]);
        }
        if (bind is not null)
        {
            c.AddRange(["--bind", P(bind.Value)]);
        }
        if (listenMs is not null)
        {
            c.AddRange(["--listen-ms", P(listenMs.Value)]);
        }
        if (startAfterMs is not null)
        {
            c.AddRange(["--start-after-ms", P(startAfterMs.Value)]);
        }
        return [.. c];
    }

    private static object[] Lan(string subnet = "10.0.0.0/24") => [Network("lan", subnet)];

    private static object[] TwoNodes(
        object? up = null,
        object? down = null,
        int count = 1000,
        int intervalUs = 100,
        int? size = null
    ) =>
        [
            Node("rx", "lan", "10.0.0.2", Recv(), down: down),
            Node(
                "tx",
                "lan",
                "10.0.0.3",
                AfterBind("rx", Send(["10.0.0.2:4000"], count, intervalUs, size)),
                wait: true,
                up: up,
                env: Binaries()
            ),
        ];

    // Runs a probe command once the receiver node's r.tsv exists: probe recv creates it right after binding its port,
    // and a datagram that reaches the port before the bind comes back as an ICMP port unreachable, which the router
    // traces as unsupported. The node needs H and D in its env.
    private static string[] AfterBind(string receiver, string[] probe) =>
        [
            "sh",
            "-c",
            $"i=0; until [ -e ../{receiver}/r.tsv ]; do i=$((i + 1)); [ \"$i\" -ge 1000 ] && exit 9; sleep 0.01; done; exec \"$H\" \"$D\" \"$@\"",
            "sh",
            .. probe,
        ];

    private static Dictionary<string, string> Binaries() => new() { ["H"] = AccRun.Host(), ["D"] = BenchProcess.BenchDll };

    // ---------------------------------------------------------------------------------------------------------
    // Measurements

    private static HashSet<int> Sent(AccRun run, string node) =>
        [.. run.Tsv(node, "s.tsv").Where(l => l[0] == "sent").Select(l => int.Parse(l[1], CultureInfo.InvariantCulture))];

    private static HashSet<int> Received(AccRun run, string node) =>
        [.. run.Tsv(node, "r.tsv").Select(l => int.Parse(l[2], CultureInfo.InvariantCulture))];

    private static HashSet<int> Replies(AccRun run, string node) =>
        [.. run.Tsv(node, "s.tsv").Where(l => l[0] == "recv").Select(l => int.Parse(l[1], CultureInfo.InvariantCulture))];

    private static SortedDictionary<string, long> DelaysByPacket(AccRun run) =>
        new(
            run.Packets()
                .ToDictionary(
                    p =>
                        $"{p.GetProperty("queue").GetString()} {p.GetProperty("id").GetString()} {p.GetProperty("seq").GetInt64()}",
                    p => p.TryGetProperty("delayUs", out var delay) ? delay.GetInt64() : -1
                ),
            StringComparer.Ordinal
        );

    private static SortedDictionary<string, string> FatesByPacket(AccRun run) =>
        new(
            run.Packets()
                .ToDictionary(
                    p =>
                        $"{p.GetProperty("queue").GetString()} {p.GetProperty("id").GetString()} {p.GetProperty("seq").GetInt64()}",
                    p => p.GetProperty("fate").GetString()!
                ),
            StringComparer.Ordinal
        );

    private static void AssertNoKernelDrops(AccRun run, params string[] nodes)
    {
        foreach (string node in nodes)
        {
            var counters = run.ReportNode(node).GetProperty("counters");
            foreach (string name in new[] { "tunTxDropped", "rcvbufErrors", "sndbufErrors", "inCsumErrors" })
            {
                Assert.True(counters.GetProperty(name).GetInt64() == 0, $"{node} {name} is {counters.GetProperty(name)}");
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void a1_two_nodes_deliver_all_ten_thousand_probe_packets()
    {
        var run = Go(Scenario(Lan(), TwoNodes(count: 10_000)));
        run.AssertExit(0);
        Assert.Equal(10_000, run.Count("tx/up", "delivered"));
        Assert.Equal(10_000, run.Count("rx/down", "delivered"));
        Assert.Equal(10_000, Received(run, "rx").Count);
        AssertNoKernelDrops(run, "tx", "rx");
    }

    [Fact]
    public void a2_five_percent_loss_matches_the_missing_sequence_numbers()
    {
        var run = Go(Scenario(Lan(), TwoNodes(up: Profile(lossPercent: 5), count: 20_000), seed: 42), ["loss"]);
        run.AssertExit(0);
        var sent = Sent(run, "tx");
        var received = Received(run, "rx");
        Assert.Equal(20_000, sent.Count);
        int missing = sent.Count - received.Count;
        double fraction = missing / 20_000.0;
        Assert.InRange(fraction, 0.045, 0.055);
        Assert.Equal(missing, run.Count("tx/up", "loss"));
        var lostInTrace = run.Packets("tx/up", "loss").Select(p => (int)p.GetProperty("seq").GetInt64()).ToHashSet();
        Assert.Equal(sent.Except(received).Order(), lostInTrace.Order());
        AssertNoKernelDrops(run, "tx", "rx");
    }

    [Fact]
    public void a3_the_same_seed_repeats_loss_and_delay_and_another_seed_does_not()
    {
        object Make() =>
            Scenario(
                Lan(),
                TwoNodes(up: Profile(delayMs: 20, jitterMs: 10), down: Profile(lossPercent: 5), count: 2_000, intervalUs: 300),
                seed: 42
            );
        var runs = new List<AccRun>();
        for (int i = 0; i < 3; i++)
        {
            var run = Go(Make(), ["loss"]);
            run.AssertExit(0);
            runs.Add(run);
        }
        var other = Go(Make(), ["loss"], args: ["--seed", "43"]);
        other.AssertExit(0);

        HashSet<int> Lost(AccRun r) => [.. Sent(r, "tx").Except(Received(r, "rx"))];
        var first = Lost(runs[0]);
        Assert.NotEmpty(first);
        Assert.Equal(first.Order(), Lost(runs[1]).Order());
        Assert.Equal(first.Order(), Lost(runs[2]).Order());
        Assert.NotEqual(first.Order(), Lost(other).Order());

        var delays = DelaysByPacket(runs[0]);
        Assert.Equal(delays, DelaysByPacket(runs[1]));
        Assert.Equal(delays, DelaysByPacket(runs[2]));
        Assert.NotEqual(delays, DelaysByPacket(other));
    }

    [Fact]
    public void a4_delay_and_jitter_bound_the_assigned_and_measured_delay()
    {
        var run = Go(Scenario(Lan(), TwoNodes(up: Profile(delayMs: 40, jitterMs: 10), count: 1_000, intervalUs: 500)));
        run.AssertExit(0);
        var assigned = run.Packets()
            .Where(p => p.GetProperty("queue").GetString() == "tx/up")
            .ToDictionary(p => (int)p.GetProperty("seq").GetInt64(), p => p.GetProperty("delayUs").GetInt64());
        Assert.Equal(1_000, assigned.Count);
        Assert.All(assigned.Values, d => Assert.InRange(d, 30_000, 50_000));
        var rows = run.Tsv("rx", "r.tsv");
        Assert.Equal(1_000, rows.Length);
        var measured = rows.Select(l =>
                (
                    seq: int.Parse(l[2], CultureInfo.InvariantCulture),
                    us: long.Parse(l[4], CultureInfo.InvariantCulture) - long.Parse(l[3], CultureInfo.InvariantCulture)
                )
            )
            .ToList();
        Assert.All(measured, m => Assert.True(m.us >= 30_000, $"seq {m.seq} measured {m.us} us"));
        double assignedMean = measured.Average(m => (double)assigned[m.seq]);
        double measuredMean = measured.Average(m => (double)m.us);
        Assert.True(
            Math.Abs(measuredMean - assignedMean) <= 2_000,
            $"measured mean {measuredMean} us, assigned mean {assignedMean} us"
        );
    }

    [Fact]
    public void a5_p99_lateness_over_two_thousand_delayed_packets_is_at_most_five_milliseconds()
    {
        var run = Go(Scenario(Lan(), TwoNodes(up: Profile(delayMs: 20), count: 2_000, intervalUs: 300)));
        run.AssertExit(0);
        Assert.Equal(2_000, run.Count("tx/up", "delivered"));
        var queue = run.ReportQueue("tx/up");
        long p99 = queue.GetProperty("latenessUs").GetProperty("p99").GetInt64();
        Assert.True(p99 <= 5_000, $"p99 lateness {p99} us");
    }

    [Fact]
    public void a6_a_rate_limit_of_ten_megabits_holds_a_twenty_megabit_offer_to_ten()
    {
        // 972 bytes of payload plus 28 bytes of headers make 1,000-byte IPv4 packets; 12,500 of them every 400 us
        // offer 20 Mbit/s for 5 s.
        var run = Go(
            Scenario(Lan(), TwoNodes(up: Profile(rateKbps: 10_000), count: 12_500, intervalUs: 400, size: 972)),
            ["queue"]
        );
        run.AssertExit(0);
        var sends = run.Tsv("tx", "s.tsv")
            .Where(l => l[0] == "sent")
            .Select(l => long.Parse(l[2], CultureInfo.InvariantCulture))
            .ToList();
        double offeredMbit = sends.Count * 1000.0 * 8 / ((sends.Max() - sends.Min()) / 1e6) / 1e6;
        Assert.True(offeredMbit >= 19.0, $"the sender offered only {offeredMbit:F2} Mbit/s");
        var recv = run.Tsv("rx", "r.tsv").Select(l => long.Parse(l[4], CultureInfo.InvariantCulture)).ToList();
        double receivedMbit = recv.Count * 1000.0 * 8 / ((recv.Max() - recv.Min()) / 1e6) / 1e6;
        Assert.InRange(receivedMbit, 9.5, 10.5);
        int drops = run.Count("tx/up", "queue");
        Assert.True(drops > 0, "no packet was dropped as queue");
        Assert.Equal(12_500, run.Count("tx/up", "delivered") + drops);
        Assert.Equal(run.Count("tx/up", "delivered"), recv.Count);
    }

    private static readonly string[] Levels = ["endpoint-independent", "address-dependent", "address-and-port-dependent"];

    [Fact]
    public void a7_the_nine_mapping_and_filtering_combinations_behave_as_configured()
    {
        var failures = new List<string>();
        foreach (string mapping in Levels)
        {
            foreach (string filtering in Levels)
            {
                string label = $"{mapping}/{filtering}";
                var reported = new Dictionary<string, string>();
                // Mapping: one inside socket sends to four endpoints, two addresses with two ports each.
                var mapRun = Go(
                    Scenario(
                        [Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24")],
                        [
                            Node("r1", "internet", "203.0.113.20", Reflect(4000, 4001)),
                            Node("r2", "internet", "203.0.113.21", Reflect(4000, 4001)),
                            Node(
                                "c",
                                "home",
                                "192.168.1.2",
                                Send(
                                    ["203.0.113.20:4000", "203.0.113.20:4001", "203.0.113.21:4000", "203.0.113.21:4001"],
                                    4,
                                    1_000,
                                    bind: 5000,
                                    listenMs: 800,
                                    startAfterMs: 700
                                ),
                                wait: true
                            ),
                        ],
                        [Nat("nat", "home", "internet", "203.0.113.10", mapping: mapping, filtering: filtering)]
                    )
                );
                mapRun.AssertExit(0);
                foreach (var l in mapRun.Tsv("c", "s.tsv").Where(l => l[0] == "recv"))
                {
                    reported[l[4]] = l[5];
                }
                if (reported.Count != 4)
                {
                    failures.Add($"{label}: {reported.Count} of 4 replies arrived");
                    continue;
                }
                Assert.All(reported.Values, v => Assert.StartsWith("203.0.113.10:", v));
                string R(string dest) => reported[dest];
                int distinct = reported.Values.Distinct().Count();
                bool sameAddress =
                    R("203.0.113.20:4000") == R("203.0.113.20:4001") && R("203.0.113.21:4000") == R("203.0.113.21:4001");
                switch (mapping)
                {
                    case "endpoint-independent" when distinct != 1:
                    case "address-dependent" when !(sameAddress && distinct == 2):
                    case "address-and-port-dependent" when distinct != 4:
                        failures.Add(
                            $"{label}: reported outside endpoints {string.Join(' ', reported.Select(kv => kv.Key + "=" + kv.Value))}"
                        );
                        break;
                }

                // Filtering: after the inside socket sent to 203.0.113.20:4000 (outside port 5000, kept), the same
                // address from another port and another address each send unsolicited packets to it.
                var filterRun = Go(
                    Scenario(
                        [Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24")],
                        [
                            Node(
                                "r1",
                                "internet",
                                "203.0.113.20",
                                [
                                    "sh",
                                    "-c",
                                    "\"$H\" \"$D\" probe reflect --port 4000 & \"$H\" \"$D\" probe send --bind 4001 --to 203.0.113.10:5000 --count 1 --start-after-ms 1300 --listen-ms 100 --out s.tsv; wait",
                                ],
                                env: Binaries()
                            ),
                            Node(
                                "r2",
                                "internet",
                                "203.0.113.21",
                                Send(["203.0.113.10:5000"], 1, 1_000, bind: 4000, listenMs: 100, startAfterMs: 1300)
                            ),
                            Node(
                                "c",
                                "home",
                                "192.168.1.2",
                                Send(["203.0.113.20:4000"], 1, 1_000, bind: 5000, listenMs: 1_800, startAfterMs: 700),
                                wait: true
                            ),
                        ],
                        [Nat("nat", "home", "internet", "203.0.113.10", mapping: mapping, filtering: filtering)]
                    ),
                    ["filtered"]
                );
                filterRun.AssertExit(0);
                var sources = filterRun.Tsv("c", "s.tsv").Where(l => l[0] == "recv").Select(l => l[4]).ToHashSet();
                bool solicited = sources.Contains("203.0.113.20:4000");
                bool sameAddressOtherPort = sources.Contains("203.0.113.20:4001");
                bool otherAddress = sources.Contains("203.0.113.21:4000");
                bool wantOtherPort = filtering != "address-and-port-dependent";
                bool wantOtherAddress = filtering == "endpoint-independent";
                if (!solicited || sameAddressOtherPort != wantOtherPort || otherAddress != wantOtherAddress)
                {
                    failures.Add(
                        $"{label}: client heard {string.Join(' ', sources.Order())}; expected reply={true} same-address-other-port={wantOtherPort} other-address={wantOtherAddress}"
                    );
                }
                int filteredLines = filterRun.Packets("router", "filtered").Count();
                int expectedFiltered = (wantOtherPort ? 0 : 1) + (wantOtherAddress ? 0 : 1);
                if (filteredLines != expectedFiltered)
                {
                    failures.Add($"{label}: {filteredLines} filtered lines, expected {expectedFiltered}");
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    private static void AssertReflectedThrough(AccRun run, string outsideAddress, int count)
    {
        run.AssertExit(0);
        var replies = run.Tsv("c", "s.tsv").Where(l => l[0] == "recv").ToList();
        Assert.Equal(count, replies.Count);
        Assert.All(replies, l => Assert.StartsWith(outsideAddress + ":", l[5]));
    }

    [Fact]
    public void a8_a_reflector_sees_the_outermost_nat_through_a_double_nat_and_a_carrier_grade_nat()
    {
        foreach (
            var (middle, middleSubnet, inner) in new[]
            {
                ("isp", "10.0.0.0/24", "10.0.0.2"),
                ("carrier", "100.64.0.0/10", "100.64.0.2"),
            }
        )
        {
            var run = Go(
                Scenario(
                    [Network("internet", "203.0.113.0/24"), Network(middle, middleSubnet), Network("home", "192.168.1.0/24")],
                    [
                        Node("r", "internet", "203.0.113.20", Reflect(4000)),
                        Node(
                            "c",
                            "home",
                            "192.168.1.2",
                            Send(["203.0.113.20:4000"], 5, 2_000, listenMs: 800, startAfterMs: 700),
                            wait: true
                        ),
                    ],
                    [Nat("home-nat", "home", middle, inner), Nat("outer-nat", middle, "internet", "203.0.113.10")]
                )
            );
            AssertReflectedThrough(run, "203.0.113.10", 5);
        }
    }

    [Fact]
    public void a9_a_mapping_idle_past_its_timeout_expires_and_inbound_packets_are_filtered()
    {
        var run = Go(
            Scenario(
                [Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24")],
                [
                    Node("r", "internet", "203.0.113.20", Reflect(4000)),
                    Node(
                        "x",
                        "internet",
                        "203.0.113.21",
                        Send(["203.0.113.10:5000"], 1, 1_000, bind: 4000, listenMs: 100, startAfterMs: 3_800)
                    ),
                    Node(
                        "c",
                        "home",
                        "192.168.1.2",
                        Send(["203.0.113.20:4000"], 1, 1_000, bind: 5000, listenMs: 4_500, startAfterMs: 700),
                        wait: true
                    ),
                ],
                [Nat("nat", "home", "internet", "203.0.113.10", type: "full-cone", mappingTimeoutSeconds: 2)]
            ),
            ["filtered"]
        );
        run.AssertExit(0);
        var created = run.Trace.Where(t => t.TryGetProperty("mapping", out var m) && m.GetString() == "created").ToList();
        var expired = run.Trace.Where(t => t.TryGetProperty("mapping", out var m) && m.GetString() == "expired").ToList();
        Assert.Single(created);
        Assert.Single(expired);
        long idleUs = expired[0].GetProperty("t").GetInt64() - created[0].GetProperty("t").GetInt64();
        Assert.True(idleUs >= 2_000_000, $"the mapping expired {idleUs} us after it was created");
        var filtered = run.Packets("router", "filtered").ToList();
        Assert.Single(filtered);
        Assert.True(filtered[0].GetProperty("t").GetInt64() > expired[0].GetProperty("t").GetInt64());
        var heard = run.Tsv("c", "s.tsv").Where(l => l[0] == "recv").Select(l => l[4]).ToList();
        Assert.Equal(["203.0.113.20:4000"], heard);
    }

    [Fact]
    public void a10_no_route_packets_never_reach_other_networks_or_the_host()
    {
        var hostAddresses = NetworkInterface
            .GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .Select(a => a.ToString())
            .Distinct()
            .ToList();
        Assert.NotEmpty(hostAddresses);
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        int hostPort = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        var targets = hostAddresses.Select(a => $"{a}:{hostPort}").Append("10.77.0.5:4000").Append("198.51.100.9:4000").ToArray();
        const int perTarget = 5;

        foreach (bool behindNat in new[] { false, true })
        {
            object[] networks = behindNat
                ? [Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24"), Network("other", "10.77.0.0/24")]
                : [Network("internet", "203.0.113.0/24"), Network("other", "10.77.0.0/24")];
            string network = behindNat ? "home" : "internet";
            string address = behindNat ? "192.168.1.2" : "203.0.113.2";
            var run = Go(
                Scenario(
                    networks,
                    [
                        Node("bystander", "other", "10.77.0.5", Recv()),
                        Node("c", network, address, Send(targets, targets.Length * perTarget, 2_000, listenMs: 300), wait: true),
                    ],
                    behindNat ? [Nat("nat", "home", "internet", "203.0.113.10")] : null
                ),
                ["no-route"]
            );
            run.AssertExit(0);
            Assert.Equal(targets.Length * perTarget, run.Packets("router", "no-route").Count());
            Assert.Equal(0, run.Count("bystander/down", "delivered"));
            Assert.Empty(run.Tsv("bystander", "r.tsv"));
        }
        Assert.Equal(0, listener.Available);
        listener.Client.ReceiveTimeout = 500;
        Assert.Throws<SocketException>(() =>
        {
            var remote = new IPEndPoint(IPAddress.Any, 0);
            listener.Receive(ref remote);
        });
    }

    [Fact]
    public void a11_invalid_scenarios_and_arguments_exit_two_naming_the_path_or_argument()
    {
        string Ok(string extra = "") =>
            "{\"networks\":[{\"name\":\"lan\",\"subnet\":\"10.0.0.0/24\"}],\"nodes\":[{\"name\":\"a\",\"network\":\"lan\",\"address\":\"10.0.0.2\",\"command\":[\"sh\",\"-c\",\"true\"],\"wait\":true"
            + extra
            + "}]}";
        var cases = new (string Label, string Json, string Expect, bool PreCreate)[]
        {
            (
                "overlapping subnets on one chain",
                "{\"networks\":[{\"name\":\"a\",\"subnet\":\"10.0.0.0/24\"},{\"name\":\"b\",\"subnet\":\"10.0.0.128/25\"}],"
                    + "\"nats\":[{\"name\":\"n\",\"inside\":\"b\",\"outside\":\"a\",\"address\":\"10.0.0.5\",\"type\":\"full-cone\"}],"
                    + "\"nodes\":[{\"name\":\"a1\",\"network\":\"b\",\"address\":\"10.0.0.130\",\"command\":[\"sh\",\"-c\",\"true\"],\"wait\":true}]}",
                @"networks\[\d+\]",
                false
            ),
            ("address outside its subnet", Ok().Replace("10.0.0.2", "10.9.9.9"), @"nodes\[0\][^\n]*address", false),
            (
                "duplicate name",
                "{\"networks\":[{\"name\":\"lan\",\"subnet\":\"10.0.0.0/24\"}],\"nodes\":["
                    + "{\"name\":\"a\",\"network\":\"lan\",\"address\":\"10.0.0.2\",\"command\":[\"sh\",\"-c\",\"true\"],\"wait\":true},"
                    + "{\"name\":\"a\",\"network\":\"lan\",\"address\":\"10.0.0.3\",\"command\":[\"sh\",\"-c\",\"true\"]}]}",
                @"nodes\[1\][^\n]*name",
                false
            ),
            (
                "unknown network",
                Ok().Replace("\"network\":\"lan\"", "\"network\":\"nowhere\""),
                @"nodes\[0\][^\n]*network",
                false
            ),
            (
                "two NATs with one inside network",
                "{\"networks\":[{\"name\":\"a\",\"subnet\":\"10.0.0.0/24\"},{\"name\":\"b\",\"subnet\":\"10.1.0.0/24\"},{\"name\":\"c\",\"subnet\":\"10.2.0.0/24\"}],"
                    + "\"nats\":[{\"name\":\"n1\",\"inside\":\"a\",\"outside\":\"b\",\"address\":\"10.1.0.2\",\"type\":\"full-cone\"},"
                    + "{\"name\":\"n2\",\"inside\":\"a\",\"outside\":\"c\",\"address\":\"10.2.0.2\",\"type\":\"full-cone\"}],"
                    + "\"nodes\":[{\"name\":\"a1\",\"network\":\"a\",\"address\":\"10.0.0.3\",\"command\":[\"sh\",\"-c\",\"true\"],\"wait\":true}]}",
                @"nats\[\d+\]",
                false
            ),
            (
                "NAT cycle",
                "{\"networks\":[{\"name\":\"a\",\"subnet\":\"10.0.0.0/24\"},{\"name\":\"b\",\"subnet\":\"10.1.0.0/24\"}],"
                    + "\"nats\":[{\"name\":\"n1\",\"inside\":\"a\",\"outside\":\"b\",\"address\":\"10.1.0.2\",\"type\":\"full-cone\"},"
                    + "{\"name\":\"n2\",\"inside\":\"b\",\"outside\":\"a\",\"address\":\"10.0.0.2\",\"type\":\"full-cone\"}],"
                    + "\"nodes\":[{\"name\":\"a1\",\"network\":\"a\",\"address\":\"10.0.0.3\",\"command\":[\"sh\",\"-c\",\"true\"],\"wait\":true}]}",
                @"nats\[\d+\]",
                false
            ),
            ("jitter above delay", Ok(",\"up\":{\"delayMs\":5,\"jitterMs\":10}"), "jitterMs", false),
            ("unknown property", Ok(",\"bogusProperty\":1"), "bogusProperty", false),
            ("existing --out directory", Ok(), "--out", true),
            (
                "probe port in the ephemeral range",
                Ok().Replace("[\"sh\",\"-c\",\"true\"]", "[\"probe\",\"reflect\",\"--port\",\"40000\"]"),
                @"--port|nodes\[0\][^\n]*command",
                false
            ),
        };
        var failures = new List<string>();
        foreach (var (label, json, expect, preCreate) in cases)
        {
            string dir = TempDir();
            string path = Path.Combine(dir, "scenario.json");
            File.WriteAllText(path, json);
            string outDir = Path.Combine(dir, "out");
            if (preCreate)
            {
                Directory.CreateDirectory(outDir);
            }
            var result = BenchProcess.Run(["run", path, "--out", outDir]);
            if (result.ExitCode != 2)
            {
                failures.Add($"{label}: exit {result.ExitCode}; stderr: {result.StandardError.Trim()}");
            }
            else if (!Regex.IsMatch(result.StandardError, expect))
            {
                failures.Add($"{label}: stderr does not match /{expect}/: {result.StandardError.Trim()}");
            }
        }
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }

    [Fact]
    public void a12_a_missing_prerequisite_exits_four_and_starts_no_node()
    {
        string startedFile = Path.Combine(TempDir(), "started");
        object Make() =>
            Scenario(
                Lan(),
                [
                    Node(
                        "a",
                        "lan",
                        "10.0.0.2",
                        ["sh", "-c", "echo started > \"$STARTED\""],
                        wait: true,
                        env: new() { ["STARTED"] = startedFile }
                    ),
                ]
            );

        string bin = TempDir();
        foreach (string tool in new[] { "setpriv", "nsenter", "ip", "sh", "env", "timeout", "sleep", "cat", "true" })
        {
            string? real = AccRun.OnPath(tool);
            if (real is not null)
            {
                File.CreateSymbolicLink(Path.Combine(bin, tool), real);
            }
        }
        var noUnshare = Go(Make(), env: new() { ["PATH"] = bin });
        noUnshare.AssertExit(4);
        Assert.Contains("unshare", noUnshare.Result.StandardError);
        Assert.False(File.Exists(startedFile));
        Assert.False(
            Directory.Exists(Path.Combine(noUnshare.Out, "nodes"))
                && Directory.EnumerateFileSystemEntries(Path.Combine(noUnshare.Out, "nodes")).Any()
        );

        var noTun = Go(Make(), env: new() { ["DOMENT_BENCH_TUN"] = "/nonexistent/tun" });
        noTun.AssertExit(4);
        Assert.Contains("unshare", noTun.Result.StandardError);
        Assert.Matches(@"/nonexistent/tun|No such file", noTun.Result.StandardError);
        Assert.False(File.Exists(startedFile));
    }

    [Fact]
    public void a13_no_process_or_interface_is_left_after_a_normal_a_timed_out_a_terminated_or_a_killed_run()
    {
        // Every run's own checks (no process carrying the marker, the same interfaces) run in AccRun.Execute.
        var normal = Go(
            Scenario(
                Lan(),
                [Node("a", "lan", "10.0.0.2", ["sleep", "0.5"], wait: true), Node("b", "lan", "10.0.0.3", ["sleep", "600"])]
            )
        );
        normal.AssertExit(0);

        var timedOut = Go(Scenario(Lan(), [Node("a", "lan", "10.0.0.2", ["sleep", "600"], wait: true)], timeoutSeconds: 2));
        timedOut.AssertExit(3);

        var terminated = Go(
            Scenario(Lan(), [Node("a", "lan", "10.0.0.2", ["sleep", "600"], wait: true)]),
            during: (run, bench) =>
            {
                run.WaitForProcess("sleep");
                bench.Signal("TERM");
            }
        );
        terminated.AssertExit(3);
        Assert.True(File.Exists(Path.Combine(terminated.Out, "report.json")), "no report.json after SIGTERM");

        var killed = Go(
            Scenario(Lan(), [Node("a", "lan", "10.0.0.2", ["sleep", "600"], wait: true)]),
            during: (run, bench) =>
            {
                run.WaitForProcess("sleep");
                bench.Signal("KILL");
            }
        );
        Assert.NotEqual(0, killed.Result.ExitCode);
    }

    [Fact]
    public void a14_a_failing_node_ends_the_run_with_exit_one_and_is_named_in_the_report()
    {
        var waited = Go(
            Scenario(Lan(), [Node("bad", "lan", "10.0.0.2", ["sh", "-c", "echo oops-from-bad; exit 7"], wait: true)])
        );
        waited.AssertExit(1);
        var bad = waited.ReportNode("bad");
        Assert.Equal(7, bad.GetProperty("exitCode").GetInt32());
        Assert.Contains("oops-from-bad", waited.Log("bad"));

        var unwaited = Go(
            Scenario(
                Lan(),
                [
                    Node("worker", "lan", "10.0.0.2", ["sh", "-c", "echo says-worker; sleep 0.3; exit 3"]),
                    Node("main", "lan", "10.0.0.3", ["sleep", "1.5"], wait: true),
                ]
            )
        );
        unwaited.AssertExit(1);
        Assert.Equal(3, unwaited.ReportNode("worker").GetProperty("exitCode").GetInt32());
        Assert.Equal(0, unwaited.ReportNode("main").GetProperty("exitCode").GetInt32());
        Assert.Contains("says-worker", unwaited.Log("worker"));
    }

    [Fact]
    public void a15_tcp_icmp_and_fragments_are_not_forwarded_and_are_counted_as_unsupported()
    {
        foreach (
            var (label, sender, minimum) in new (string, string[], int)[]
            {
                ("tcp", ["timeout", "2", "bash", "-c", "exec 3<>/dev/tcp/10.0.0.2/80"], 1),
                ("icmp", ["ping", "-c", "2", "-W", "1", "10.0.0.2"], 2),
                ("fragment", Send(["10.0.0.2:4000"], 2, 10_000, size: 4_000), 4),
            }
        )
        {
            var run = Go(
                Scenario(Lan(), [Node("rx", "lan", "10.0.0.2", Recv()), Node("tx", "lan", "10.0.0.3", sender, wait: true)]),
                ["unsupported"]
            );
            var unsupported = run.Packets("router", "unsupported").ToList();
            Assert.True(
                unsupported.Count >= minimum,
                $"{label}: {unsupported.Count} unsupported lines, expected at least {minimum}\n{run.Result.StandardError}"
            );
            Assert.Equal(
                unsupported.Count,
                run.ReportQueue("router").GetProperty("fates").GetProperty("unsupported").GetProperty("packets").GetInt32()
            );
            Assert.Empty(run.Packets("rx/down", "delivered"));
            Assert.Empty(run.Tsv("rx", "r.tsv"));
        }
    }

    [Fact]
    public void a20_a_packet_to_the_own_nats_outside_address_is_dropped_as_hairpin()
    {
        var run = Go(
            Scenario(
                [Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24")],
                [
                    Node("r", "internet", "203.0.113.20", Reflect(4000)),
                    Node(
                        "c",
                        "home",
                        "192.168.1.2",
                        Send(["203.0.113.20:4000", "203.0.113.10:5000"], 20, 2_000, bind: 5000, listenMs: 600, startAfterMs: 700),
                        wait: true
                    ),
                ],
                [Nat("nat", "home", "internet", "203.0.113.10", type: "full-cone")]
            ),
            ["hairpin"]
        );
        run.AssertExit(0);
        Assert.Equal(10, run.Packets("router", "hairpin").Count());
        Assert.Equal(10, run.ReportQueue("router").GetProperty("fates").GetProperty("hairpin").GetProperty("packets").GetInt32());
        var heard = run.Tsv("c", "s.tsv").Where(l => l[0] == "recv").Select(l => l[4]).Distinct().ToList();
        Assert.Equal(["203.0.113.20:4000"], heard);
        Assert.Equal(10, run.Tsv("c", "s.tsv").Count(l => l[0] == "recv"));
    }

    [Fact]
    public void a21_a_failing_setup_step_exits_five_and_names_node_step_command_and_error()
    {
        string bin = TempDir();
        string realIp = AccRun.OnPath("ip")!;
        string stub = Path.Combine(bin, "ip");
        File.WriteAllText(
            stub,
            $"#!/bin/sh\ncase \"$*\" in *addr*add*) echo 'stub-ip: refusing addr add' >&2; exit 1;; esac\nexec {realIp} \"$@\"\n"
        );
        using (var chmod = Process.Start("chmod", ["+x", stub])!)
        {
            chmod.WaitForExit();
        }
        var run = Go(
            Scenario(Lan(), [Node("victim", "lan", "10.0.0.2", ["sleep", "600"], wait: true)]),
            env: new() { ["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH") }
        );
        run.AssertExit(5);
        string error = run.Result.StandardError;
        Assert.Contains("victim", error);
        Assert.Contains("stub-ip: refusing addr add", error);
        Assert.Matches(@"addr\b.*\badd", error);
        var failure = run.Report.GetProperty("setupFailure");
        Assert.Equal("victim", failure.GetProperty("node").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failure.GetProperty("step").GetString()));
        Assert.Contains("addr", failure.GetProperty("command").GetString());
        Assert.Contains("stub-ip: refusing addr add", failure.GetProperty("stderr").GetString());
    }

    [Fact]
    public void a22_twenty_nodes_started_at_once_see_their_network_and_clean_signal_state()
    {
        const string script =
            "while IFS= read -r l; do case $l in SigIgn:*|SigBlk:*) printf '%s\\n' \"$l\";; esac; done < /proc/$$/status; ip -o -4 addr show; ip -o link show lo";
        var nodes = Enumerable
            .Range(0, 20)
            .Select(i => (object)Node($"n{i}", "lan", $"10.0.0.{i + 2}", ["sh", "-c", script], wait: true))
            .ToArray();
        var run = Go(Scenario(Lan(), nodes), ignoreInterrupts: true, timeoutSeconds: 120);
        run.AssertExit(0);
        for (int i = 0; i < 20; i++)
        {
            string log = run.Log($"n{i}");
            Assert.Matches($@"(?m)^\d+: (?!lo\b)\S+\s+inet 10\.0\.0\.{i + 2}/24", log);
            Assert.Matches(@"(?m)^\d+: lo: <LOOPBACK,UP,LOWER_UP>", log);
            Assert.Matches(@"(?m)^SigIgn:\s+0000000000000000$", log);
            Assert.Matches(@"(?m)^SigBlk:\s+0000000000000000$", log);
        }
    }

    [Fact]
    public void a24_no_end_to_end_trace_holds_an_unprovoked_fate_when_nothing_is_impaired()
    {
        var flat = Go(Scenario(Lan(), TwoNodes(count: 3_000)));
        var viaNat = Go(
            Scenario(
                [Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24")],
                [
                    Node("r", "internet", "203.0.113.20", Echo()),
                    Node("c", "home", "192.168.1.2", Send(["203.0.113.20:4000"], 500, 1_000, listenMs: 500), wait: true),
                ],
                [Nat("nat", "home", "internet", "203.0.113.10")]
            )
        );
        var exitedReceiver = Go(
            Scenario(
                Lan(),
                [
                    Node(
                        "rx",
                        "lan",
                        "10.0.0.2",
                        ["sh", "-c", "timeout 1 \"$H\" \"$D\" probe recv --port 4000 --out r.tsv; exit 0"],
                        env: Binaries()
                    ),
                    Node("tx", "lan", "10.0.0.3", Send(["10.0.0.2:4000"], 30, 100_000), wait: true),
                ]
            ),
            ["node-exited"]
        );
        foreach (var run in new[] { flat, viaNat, exitedReceiver })
        {
            run.AssertExit(0);
            Assert.NotEmpty(run.Packets());
            Assert.All(run.Packets(), p => Assert.True(BenchRun.Allowed(p, []), $"unprovoked fate: {p}"));
        }
    }

    [Fact]
    public void a26_an_inner_bench_killed_by_a_signal_or_that_hangs_ends_the_run_with_exit_six()
    {
        var killed = Go(
            Scenario(Lan(), [Node("a", "lan", "10.0.0.2", ["sleep", "600"], wait: true)], timeoutSeconds: 60),
            during: (run, bench) =>
            {
                run.WaitForProcess("sleep");
                int inner = run.Marked()
                    .Single(pid =>
                    {
                        var args = AccRun.ReadProc(pid, "cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries);
                        return args.Length > 1
                            && args.Contains("inner")
                            && Path.GetFileNameWithoutExtension(args[0]) is "dotnet" or "doment-bench";
                    });
                using var kill = Process.Start("kill", ["-KILL", P(inner)])!;
                kill.WaitForExit();
            }
        );
        killed.AssertExit(6);
        Assert.Contains("signal", killed.Result.StandardError, StringComparison.OrdinalIgnoreCase);

        var hung = Go(
            Scenario(Lan(), [Node("a", "lan", "10.0.0.2", ["sleep", "600"], wait: true)], timeoutSeconds: 3),
            env: new() { ["DOMENT_BENCH_TEST_INNER"] = "hang" }
        );
        hung.AssertExit(6);
        Assert.True(
            hung.Seconds >= 12 && hung.Seconds <= 14.5,
            $"the run took {hung.Seconds:F1} s; the launch must be killed by 13 s after it started"
        );
        Assert.False(string.IsNullOrWhiteSpace(hung.Result.StandardError));
    }

    [Fact]
    public void a27_two_homes_with_the_same_subnet_reach_one_reflector_through_two_nats()
    {
        var run = Go(
            Scenario(
                [Network("internet", "203.0.113.0/24"), Network("home1", "192.168.1.0/24"), Network("home2", "192.168.1.0/24")],
                [
                    Node("r", "internet", "203.0.113.20", Reflect(4000)),
                    Node(
                        "h1",
                        "home1",
                        "192.168.1.2",
                        Send(["203.0.113.20:4000"], 5, 2_000, bind: 5000, listenMs: 800, startAfterMs: 700),
                        wait: true
                    ),
                    Node(
                        "h2",
                        "home2",
                        "192.168.1.2",
                        Send(["203.0.113.20:4000"], 5, 2_000, bind: 5000, listenMs: 800, startAfterMs: 700),
                        wait: true
                    ),
                ],
                [Nat("nat1", "home1", "internet", "203.0.113.10"), Nat("nat2", "home2", "internet", "203.0.113.11")]
            )
        );
        run.AssertExit(0);
        foreach (var (node, outside) in new[] { ("h1", "203.0.113.10"), ("h2", "203.0.113.11") })
        {
            var replies = run.Tsv(node, "s.tsv").Where(l => l[0] == "recv").ToList();
            Assert.Equal(5, replies.Count);
            Assert.All(replies, l => Assert.StartsWith(outside + ":", l[5]));
        }
    }

    [Fact]
    public void a28_packets_released_after_the_receiver_exited_are_node_exited_and_its_counters_remain()
    {
        var run = Go(
            Scenario(
                Lan(),
                [
                    Node(
                        "rx",
                        "lan",
                        "10.0.0.2",
                        ["sh", "-c", "timeout 1 \"$H\" \"$D\" probe recv --port 4000 --out r.tsv; exit 0"],
                        env: Binaries()
                    ),
                    Node("tx", "lan", "10.0.0.3", Send(["10.0.0.2:4000"], 40, 100_000, startAfterMs: 300), wait: true),
                ]
            ),
            ["node-exited"]
        );
        run.AssertExit(0);
        long endUs = run.ReportNode("rx").GetProperty("endUs").GetInt64();
        var exitedSeqs = run.Packets("router", "node-exited")
            .ToDictionary(p => p.GetProperty("seq").GetInt64(), p => p.GetProperty("t").GetInt64());
        var lateSeqs = run.Packets()
            .Where(p => p.GetProperty("queue").GetString() == "rx/down" && p.GetProperty("t").GetInt64() >= endUs + 100_000)
            .Select(p => p.GetProperty("seq").GetInt64())
            .ToList();
        Assert.NotEmpty(lateSeqs);
        Assert.All(
            lateSeqs,
            seq =>
                Assert.True(
                    exitedSeqs.ContainsKey(seq),
                    $"seq {seq} was released after the receiver exited and has no node-exited line"
                )
        );
        var receivedSeqs = Received(run, "rx");
        Assert.All(lateSeqs, seq => Assert.DoesNotContain((int)seq, receivedSeqs));
        Assert.Equal(
            exitedSeqs.Count,
            run.ReportQueue("router").GetProperty("fates").GetProperty("node-exited").GetProperty("packets").GetInt32()
        );
        Assert.True(run.Count("rx/down", "delivered") > 0, "nothing was delivered while the receiver ran");
        var counters = run.ReportNode("rx").GetProperty("counters");
        foreach (string name in new[] { "tunTxDropped", "rcvbufErrors", "sndbufErrors", "inCsumErrors", "noPorts" })
        {
            Assert.Equal(JsonValueKind.Number, counters.GetProperty(name).ValueKind);
        }
    }

    [Fact]
    public void a29_replies_through_an_echo_node_repeat_with_the_same_seed()
    {
        foreach (bool behindNat in new[] { false, true })
        {
            object Make() =>
                behindNat
                    ? Scenario(
                        [Network("internet", "203.0.113.0/24"), Network("home", "192.168.1.0/24")],
                        [
                            Node("echo", "internet", "203.0.113.20", Echo(), up: Profile(delayMs: 20, jitterMs: 10)),
                            Node(
                                "c",
                                "home",
                                "192.168.1.2",
                                Send(["203.0.113.20:4000"], 1_000, 300, listenMs: 600, startAfterMs: 700),
                                wait: true,
                                down: Profile(lossPercent: 5)
                            ),
                        ],
                        [Nat("nat", "home", "internet", "203.0.113.10")]
                    )
                    : Scenario(
                        Lan(),
                        [
                            Node("echo", "lan", "10.0.0.2", Echo(), up: Profile(delayMs: 20, jitterMs: 10)),
                            Node(
                                "c",
                                "lan",
                                "10.0.0.3",
                                Send(["10.0.0.2:4000"], 1_000, 300, listenMs: 600, startAfterMs: 700),
                                wait: true,
                                down: Profile(lossPercent: 5)
                            ),
                        ]
                    );
            var runs = new List<AccRun>();
            for (int i = 0; i < 3; i++)
            {
                var run = Go(Make(), ["loss"]);
                run.AssertExit(0);
                runs.Add(run);
            }
            HashSet<int> Lost(AccRun r) => [.. Sent(r, "c").Except(Replies(r, "c"))];
            var lost = Lost(runs[0]);
            Assert.True(lost.Count > 0, $"behindNat={behindNat}: no reply was lost");
            Assert.True(lost.Count < 1_000, $"behindNat={behindNat}: no reply arrived");
            Assert.Equal(lost.Order(), Lost(runs[1]).Order());
            Assert.Equal(lost.Order(), Lost(runs[2]).Order());
            var delays = DelaysByPacket(runs[0]);
            Assert.Equal(delays, DelaysByPacket(runs[1]));
            Assert.Equal(delays, DelaysByPacket(runs[2]));
        }
    }
}

/// <summary>One run of the bench on a generated scenario, with the checks every run must pass.</summary>
internal sealed partial class AccRun : IDisposable
{
    public const string MarkerName = "ACC_RUN_MARK";

    private AccRun(string dir)
    {
        Dir = dir;
        Out = Path.Combine(dir, "out");
    }

    public string Dir { get; }

    public string Out { get; }

    public string Marker { get; } = Guid.NewGuid().ToString("N");

    public BenchResult Result { get; private set; } = new(-1, string.Empty, string.Empty);

    public double Seconds { get; private set; }

    public List<JsonElement> Trace { get; } = [];

    public JsonElement Report { get; private set; }

    public static string Host()
    {
        string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(host) && File.Exists(host))
        {
            return host;
        }
        string? root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, "dotnet")))
        {
            return Path.Combine(root, "dotnet");
        }
        return OnPath("dotnet") ?? "dotnet";
    }

    public static string? OnPath(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, tool))
            .FirstOrDefault(File.Exists);

    public static AccRun Execute(
        object scenario,
        string[] provoked,
        string[] args,
        Dictionary<string, string?>? env,
        int timeoutSeconds,
        bool ignoreInterrupts,
        Action<AccRun, RunningBench>? during,
        bool precreateOut
    )
    {
        var run = new AccRun(Directory.CreateTempSubdirectory("acc-run-").FullName);
        string scenarioPath = Path.Combine(run.Dir, "scenario.json");
        File.WriteAllText(scenarioPath, JsonSerializer.Serialize(scenario));
        if (precreateOut)
        {
            Directory.CreateDirectory(run.Out);
        }
        var environment = new Dictionary<string, string?>(env ?? []) { [MarkerName] = run.Marker };
        string[] argv = ["run", scenarioPath, "--out", run.Out, .. args];

        string[] linksBefore = Links();
        var clock = Stopwatch.StartNew();
        using (var bench = BenchProcess.Start(argv, environment, TimeSpan.FromSeconds(timeoutSeconds), ignoreInterrupts))
        {
            during?.Invoke(run, bench);
            run.Result = bench.Wait();
        }
        run.Seconds = clock.Elapsed.TotalSeconds;

        var left = Stopwatch.StartNew();
        List<int> marked;
        while ((marked = run.Marked()).Count > 0 && left.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(50);
        }
        Assert.True(marked.Count == 0, "processes of the run are alive after its exit: " + string.Join(' ', marked));
        Assert.Equal(linksBefore, Links());

        string tracePath = Path.Combine(run.Out, "trace.jsonl");
        if (File.Exists(tracePath))
        {
            foreach (string line in File.ReadLines(tracePath))
            {
                run.Trace.Add(JsonDocument.Parse(line).RootElement.Clone());
            }
            var unexpected = run.Packets().Where(p => !BenchRun.Allowed(p, provoked)).ToList();
            Assert.True(unexpected.Count == 0, "unexpected fates: " + string.Join('\n', unexpected.Take(5)));
        }
        string reportPath = Path.Combine(run.Out, "report.json");
        if (File.Exists(reportPath))
        {
            run.Report = JsonDocument.Parse(File.ReadAllText(reportPath)).RootElement.Clone();
        }
        return run;
    }

    public IEnumerable<JsonElement> Packets() => Trace.Where(t => t.TryGetProperty("fate", out _));

    public IEnumerable<JsonElement> Packets(string queue, string fate) =>
        Packets().Where(p => p.GetProperty("queue").GetString() == queue && p.GetProperty("fate").GetString() == fate);

    public int Count(string queue, string fate) => Packets(queue, fate).Count();

    public JsonElement ReportNode(string name) =>
        Report.GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("name").GetString() == name);

    public JsonElement ReportQueue(string queue) =>
        Report.GetProperty("queues").EnumerateArray().Single(n => n.GetProperty("queue").GetString() == queue);

    public string[][] Tsv(string node, string file)
    {
        string path = Path.Combine(Out, "nodes", node, file);
        return File.Exists(path)
            ? [.. File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t'))]
            : [];
    }

    public string Log(string node) => File.ReadAllText(Path.Combine(Out, "nodes", node + ".log"));

    public void AssertExit(int expected) =>
        Assert.True(Result.ExitCode == expected, $"exit {Result.ExitCode}, expected {expected}\n{Result.StandardError}");

    public List<int> Marked()
    {
        string needle = MarkerName + "=" + Marker;
        List<int> pids = [];
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (
                int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                && ReadProc(pid, "environ").Split('\0').Contains(needle)
            )
            {
                pids.Add(pid);
            }
        }
        return pids;
    }

    public void WaitForProcess(string command)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (
                Marked()
                    .Any(pid =>
                        ReadProc(pid, "cmdline").Split('\0').FirstOrDefault() is { } first && Path.GetFileName(first) == command
                    )
            )
            {
                Thread.Sleep(300);
                return;
            }
            Thread.Sleep(50);
        }
        Assert.Fail($"no {command} process of the run appeared within 30 s");
    }

    public static string ReadProc(int pid, string file)
    {
        try
        {
            return Encoding.UTF8.GetString(File.ReadAllBytes($"/proc/{pid}/{file}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public void Dispose() => Directory.Delete(Dir, recursive: true);

    private static string[] Links()
    {
        var info = new ProcessStartInfo("ip", ["-o", "link"]) { RedirectStandardOutput = true, UseShellExecute = false };
        using var ip = Process.Start(info)!;
        string text = ip.StandardOutput.ReadToEnd();
        Assert.True(ip.WaitForExit(10_000), "ip -o link did not exit within 10 s");
        // Only the bench's own device names: other processes on the host add and remove links of their own (Docker's
        // veth pairs and bridges) during a run.
        return
        [
            .. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split(':')[1].Trim())
                .Where(name => BenchDeviceName().IsMatch(name))
                .Order(StringComparer.Ordinal),
        ];
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^tun[0-9]+$")]
    private static partial System.Text.RegularExpressions.Regex BenchDeviceName();
}
