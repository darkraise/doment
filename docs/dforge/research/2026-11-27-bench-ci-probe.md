# CI probe for the network test bench — 2026-11-27

The probe of spec section 8's "Plan task 1" (`docs/dforge/specs/2026-11-27-network-test-bench-design.md`), written for
the two `doment-linux` CI machines.

## Verdict

| Machine | Verdict |
|---|---|
| `primary` | not run: not pushed |
| `secondary-25-10-2028` | not run: not pushed |
| this host (root, then `nobody`) | all six checks `ok` |

The plan was executed by an unattended run that performs no push, so the throwaway branch `probe/bench-ci` (commit
`af339e4`, `chore(ci): probe runners for the test bench`) was kept locally and not pushed. The CI probe is owed: push
the branch (`git push -u origin probe/bench-ci`), re-run its `probe` job until the logs' `Machine name` lines show both
machines, record each run's URL, machine and printed lines here, then delete the branch locally and on the remote. A
`FAIL` on either machine calls for the owner's ruling on the CI story (runner configuration, or not running the
end-to-end tests in CI); the bench itself does not depend on it.

## This host

Run on 2026-11-27 from the probe branch's checkout, `timeout 400 bash probe.sh`, first as root, then as `nobody`
(uid 65534) through `setpriv --reuid=65534 --regid=65534 --clear-groups`, with `HOME` set to a scratch directory and
`XDG_RUNTIME_DIR` unset (the first `nobody` attempt inherited root's `/run/user/0`, and `dotnet` failed on it with
`EACCES` before the probe program ran: a fault of that invocation, not of the host). The `runner-unit` lines show the
interactive session's unit, not a runner's. Output as `nobody`:

```text
kernel: 7.0.14-29-pve
distribution: Debian GNU/Linux 13 (trixie)
unshare: unshare from util-linux 2.41
setpriv: setpriv from util-linux 2.41
util-linux: 2.41
kernel.apparmor_restrict_unprivileged_userns: 0
kernel.unprivileged_userns_clone: 1
user.max_user_namespaces: 2147483647
ip: ip utility, iproute2-6.15.0, libbpf 1.5.0
uid: 65534
runner-unit: user@0.service
RestrictNamespaces: no
PrivateDevices: no
PrivateUsers: no
ProtectProc: default
ok launch-line
ok tun-move
ok sigterm-ignored
ok sigkill-teardown
ok held-descriptor
signal-reset output: SigBlk:	0000000000000000
signal-reset output: SigIgn:	0000000000000000
signal-reset output: spawn rc=0 pid=1164402
signal-reset output: waitpid ok exit=7
ok signal-reset
```

As root, the facts were the same except `uid: 0`, and all six checks printed `ok`.

## The signal-reset probe on this host (plan Assumptions)

`timeout 300 sh -c 'trap "" INT QUIT; exec dotnet run probe.cs'`, 2026-11-27, printed the shell's
`SigIgn: 0000000000000006`, then the child's `SigIgn: 0000000000000000` and `SigBlk: 0000000000000000`,
`spawn rc=0` and `waitpid ok exit=7`. The source (`probe.cs` on the branch):

```csharp
#:property AllowUnsafeBlocks=true
using System.Diagnostics;
using System.Runtime.InteropServices;

unsafe
{
    // Start a managed Process first, so the runtime's SIGCHLD machinery is active.
    using (var p = Process.Start("true")) { p!.WaitForExit(); }
    var argv = new[] { "/bin/sh", "-c", "grep -E '^Sig(Ign|Blk)' /proc/self/status; sleep 0.5; exit 7" };
    var ptrs = new IntPtr[argv.Length + 1];
    for (int i = 0; i < argv.Length; i++) ptrs[i] = Marshal.StringToHGlobalAnsi(argv[i]);
    var attr = Marshal.AllocHGlobal(512);
    Native.posix_spawnattr_init(attr);
    var all = Marshal.AllocHGlobal(128); var none = Marshal.AllocHGlobal(128);
    Native.sigfillset(all); Native.sigemptyset(none);
    Native.posix_spawnattr_setsigdefault(attr, all);
    Native.posix_spawnattr_setsigmask(attr, none);
    Native.posix_spawnattr_setflags(attr, 0x04 | 0x08); // SETSIGDEF | SETSIGMASK
    fixed (IntPtr* a = ptrs)
    {
        int rc = Native.posix_spawn(out int pid, "/bin/sh", IntPtr.Zero, attr, (IntPtr)a, IntPtr.Zero);
        Console.WriteLine($"spawn rc={rc} pid={pid}");
        // Let a few SIGCHLDs from other managed processes race with ours.
        for (int i = 0; i < 3; i++) { using var q = Process.Start("true"); q!.WaitForExit(); }
        int status;
        int w = Native.waitpid(pid, &status, 0);
        Console.WriteLine(w == pid ? $"waitpid ok exit={(status >> 8) & 0xff}" : $"waitpid failed errno={Marshal.GetLastPInvokeError()}");
    }
}

static unsafe partial class Native
{
    [DllImport("libc")] public static extern int posix_spawnattr_init(IntPtr a);
    [DllImport("libc")] public static extern int posix_spawnattr_setsigdefault(IntPtr a, IntPtr s);
    [DllImport("libc")] public static extern int posix_spawnattr_setsigmask(IntPtr a, IntPtr s);
    [DllImport("libc")] public static extern int posix_spawnattr_setflags(IntPtr a, short f);
    [DllImport("libc")] public static extern int sigfillset(IntPtr s);
    [DllImport("libc")] public static extern int sigemptyset(IntPtr s);
    [DllImport("libc")] public static extern int posix_spawn(out int pid, string path, IntPtr fa, IntPtr attr, IntPtr argv, IntPtr envp);
    [DllImport("libc", SetLastError = true)] public static extern int waitpid(int pid, int* status, int options);
}
```

## probe.sh

```bash
#!/usr/bin/env bash
# Throwaway CI probe for the network test bench (plan Task 1): prints the runner's facts, then one ok/FAIL line per check.
set -uo pipefail

ROOT=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)
LAUNCH=(setpriv --pdeathsig KILL -- unshare --user --map-root-user --net --pid --fork --mount --mount-proc --kill-child --)
TMP=$(mktemp -d "${TMPDIR:-/tmp}/bench-probe.XXXXXX")
MARKER=bench-probe-$$-$RANDOM
trap 'rm -rf "$TMP"' EXIT

fact() { printf '%s: %s\n' "$1" "$2"; }
ok() { echo "ok $1"; }
fail() { echo "FAIL $1: $(tr '\n' ' ' < "$2")"; }
sysctl_value() { cat "/proc/sys/${1//.//}" 2>/dev/null || echo absent; }

fact kernel "$(uname -r)"
fact distribution "$(. /etc/os-release 2>/dev/null && echo "${PRETTY_NAME:-unknown}")"
fact unshare "$(unshare --version 2>&1 | head -1)"
fact setpriv "$(setpriv --version 2>&1 | head -1)"
fact util-linux "$(unshare --version 2>&1 | head -1 | sed -n 's/.*util-linux \([0-9.]*\).*/\1/p')"
for s in kernel.apparmor_restrict_unprivileged_userns kernel.unprivileged_userns_clone user.max_user_namespaces; do
  fact "$s" "$(sysctl_value "$s")"
done
fact ip "$(command -v ip > /dev/null && ip -V 2>&1 | head -1 || echo absent)"
fact uid "$(id -u)"
UNIT=$(sed -n 's|^0::.*/\([^/]*\.service\).*|\1|p' /proc/self/cgroup | head -1)
fact runner-unit "${UNIT:-unknown}"
if [[ -n $UNIT ]] && command -v systemctl > /dev/null; then
  for p in RestrictNamespaces PrivateDevices PrivateUsers ProtectProc; do
    fact "$p" "$(systemctl show "$UNIT" -p "$p" --value 2>&1 | head -1)"
  done
else
  fact systemd "not readable (no unit or no systemctl)"
fi

# 1. Section 5's prerequisite check: the whole launch line, with a device open in place of the inner bench.
if out=$(timeout 30 "${LAUNCH[@]}" sh -c 'exec 3<>/dev/net/tun && echo tun-open' 2> "$TMP/err") && [[ $out == tun-open ]]; then
  ok launch-line
else
  fail launch-line "$TMP/err"
fi

# 2. The TUN move into a child namespace (section 2).
cat > "$TMP/move.sh" <<'INNER'
ns() { readlink "/proc/$1/ns/net"; }
ip tuntap add dev btun0 mode tun || exit 1
unshare --net -- sleep 20 &
c=$!
for _ in $(seq 50); do [ "$(ns $c)" != "$(ns $$)" ] && break; sleep 0.1; done
ip link set btun0 netns "$c" || exit 1
nsenter -t "$c" -n ip link show btun0
INNER
if out=$(timeout 30 "${LAUNCH[@]}" sh "$TMP/move.sh" 2> "$TMP/err") && grep -q btun0 <<< "$out"; then
  ok tun-move
else
  echo "$out" >> "$TMP/err"
  fail tun-move "$TMP/err"
fi

# 3. SIGTERM is ignored by the unshare --fork parent.
env BENCH_PROBE_MARKER=$MARKER timeout 30 "${LAUNCH[@]}" sleep 20 2> "$TMP/err" &
P=$!
sleep 1
kill -TERM "$(pgrep -P "$P" -x setpriv || pgrep -P "$P" -x unshare || echo "$P")" 2>> "$TMP/err"
sleep 1
if [[ -n $(pgrep -P "$P") ]] && kill -0 "$P" 2> /dev/null; then
  ok sigterm-ignored
else
  echo "unshare parent gone 1 s after SIGTERM" >> "$TMP/err"
  fail sigterm-ignored "$TMP/err"
fi
kill -KILL "$P" 2> /dev/null
wait "$P" 2> /dev/null

# 4. A SIGKILL of the setpriv parent leaves no process behind.
alive_marked() {
  grep -lsz "^BENCH_PROBE_MARKER=$1\$" /proc/[0-9]*/environ 2> /dev/null | grep -v "^/proc/$$/" | wc -l
}
MARKER4=$MARKER-kill
env BENCH_PROBE_MARKER=$MARKER4 sh -c '"$@"; true' sh "${LAUNCH[@]}" sh -c 'sleep 60 & sleep 60' 2> "$TMP/err" &
P=$!
sleep 1
before=$(alive_marked "$MARKER4")
kill -KILL "$P"
wait "$P" 2> /dev/null
sleep 2
after=$(alive_marked "$MARKER4")
if ((before > 0 && after == 0)); then
  ok sigkill-teardown
else
  echo "marked processes before $before, 2 s after SIGKILL $after" >> "$TMP/err"
  fail sigkill-teardown "$TMP/err"
fi

# 5. The held-descriptor probe: the namespace and its device outlive the child.
cat > "$TMP/hold.sh" <<'INNER'
ns() { readlink "/proc/$1/ns/net"; }
ip tuntap add dev btun1 mode tun || exit 1
unshare --net -- sleep 1 &
c=$!
for _ in $(seq 50); do [ "$(ns $c)" != "$(ns $$)" ] && break; sleep 0.1; done
exec 4< "/proc/$c/ns/net"
ip link set btun1 netns "/proc/$$/fd/4" || exit 1
wait "$c"
kill -0 "$c" 2> /dev/null && { echo "child still alive" >&2; exit 1; }
nsenter --net="/proc/$$/fd/4" ip -s link show btun1 || exit 1
nsenter --net="/proc/$$/fd/4" cat /proc/net/snmp | grep -q '^Udp:' || { echo "no Udp line in /proc/net/snmp" >&2; exit 1; }
INNER
if out=$(timeout 30 "${LAUNCH[@]}" sh "$TMP/hold.sh" 2> "$TMP/err") && grep -q btun1 <<< "$out"; then
  ok held-descriptor
else
  echo "$out" >> "$TMP/err"
  fail held-descriptor "$TMP/err"
fi

# 6. The signal-reset probe: section 5's posix_spawn mechanism under a shell that ignores SIGINT and SIGQUIT.
# Run outside the tree, so the repository's Directory.Build.props does not apply to the file-based program.
mkdir "$TMP/spawn"
cp "$ROOT/probe.cs" "$ROOT/global.json" "$TMP/spawn/"
out=$(cd "$TMP/spawn" && timeout 300 sh -c 'trap "" INT QUIT; exec dotnet run probe.cs' 2> "$TMP/err")
echo "$out" | sed 's/^/signal-reset output: /'
if grep -qP '^SigIgn:\t0000000000000000$' <<< "$out" && grep -qP '^SigBlk:\t0000000000000000$' <<< "$out" \
  && grep -q '^spawn rc=0' <<< "$out" && grep -q '^waitpid ok exit=7$' <<< "$out"; then
  ok signal-reset
else
  fail signal-reset "$TMP/err"
fi
```

## .github/workflows/ci.yml on the probe branch

```yaml
name: CI

on:
  push:
    branches: [probe/bench-ci]
  workflow_dispatch:

permissions:
  contents: read

jobs:
  probe:
    name: probe
    runs-on: [self-hosted, doment-linux]
    timeout-minutes: 10
    env:
      MSBUILDDISABLENODEREUSE: 1
      DOTNET_CLI_USE_MSBUILD_SERVER: 0
      UseSharedCompilation: false
      DOTNET_CLI_TELEMETRY_OPTOUT: 1
      TESTINGPLATFORM_TELEMETRY_OPTOUT: 1
      DOTNET_NOLOGO: 1
    steps:
      - name: Check out doment
        uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
        with:
          lfs: false
          persist-credentials: false

      - name: Set up the .NET SDK
        uses: actions/setup-dotnet@0f4a354dd5547a28c70b7853dbd95d5b67886e73 # v6.1.0
        env:
          DOTNET_INSTALL_DIR: ${{ runner.temp }}/dotnet
        with:
          global-json-file: global.json

      - name: Probe the runner for the network test bench
        run: bash probe.sh
```

## Idle-host lateness (A25)

2026-11-27, on this host (load average 3.3 at the start, nothing else running from the session that ran it):
`timeout 120 bash tools/bench.sh run a25.json --out <dir>` with this scenario exited 0, and all 2,000 packets were
`delivered` on both queues.

```json
{"networks":[{"name":"lan","subnet":"10.0.0.0/24"}],
 "nodes":[{"name":"receiver","network":"lan","address":"10.0.0.3","command":["probe","recv","--port","4000","--out","r.tsv"]},
          {"name":"sender","network":"lan","address":"10.0.0.2","command":["probe","send","--to","10.0.0.3:4000","--count","2000","--interval-us","1000","--out","s.tsv"],"wait":true,"up":{"delayMs":20}}]}
```

`report.json`: `sender/up` `latenessUs` p50 0 µs and p99 42 µs (the limit is 1,000 µs), `delayUs` p50 and p99
20,000 µs; `receiver/down` `latenessUs` p50 0 µs and p99 42 µs.

## Bench test duration (A17)

2026-11-27, on this host after the final review's fixes: `Doment.Bench.Tests` without the acceptance class
(`--filter-not-class "*NetworkTestBenchAcceptance"`) ran 116 tests in 63 s. The whole project, which now also holds
`network-test-bench.acceptance.cs`, ran 139 tests in 3 min 10 s, so A17's 120 s holds for the bench's own tests only.

## Epic branch CI (A18)

Not run. The plan ran unattended without the owner's consent to push, so `auto/network-test-bench` was not pushed and
A18 is owed, as is the CI probe of Task 1 (`probe/bench-ci`, kept locally). The register's row 1 says so.
