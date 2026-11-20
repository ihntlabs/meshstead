using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// A shared room's workspace (<c>r-</c>) on real rootless Podman, through the runner: with no sudo, no new privileges and a system that
/// belongs to root (its root is writable on this image, whose system paths are root's), a project's own packages still install into the room's volume, a Python venv under <c>/workspace</c> and a package in
/// <c>/workspace/…/node_modules</c>. Local files only (a wheel built here, a tarball packed here), so the row needs no network; it sits
/// behind the profile workload's switch, MESHSTEAD_TEST_NETWORK=1, with the rows it belongs beside. <c>PYTHONNOUSERSITE=1</c> is set
/// as every workspace profile sets it. The row first checks its premises, so it cannot pass in a workspace that has sudo or whose
/// system paths the agent can write.
/// </summary>
[Collection("podman")]
public sealed class RoomWorkspaceInstallTests(PodmanFixture podman) : IAsyncLifetime
{
    private const string SkipReason =
        "Behind the profile workload's switch; set MESHSTEAD_TEST_NETWORK=1. See the README, \"For contributors\".";

    private readonly string _prefix = podman.NewPrefix();
    private readonly string _key = PodmanFixture.NewKey("shared");
    private ContainerSandboxRunner _runner = null!;

    public async ValueTask InitializeAsync() => _runner = await podman.StartRunnerAsync(_prefix);

    public async ValueTask DisposeAsync() => await podman.RemoveAllAsync(_prefix);

    [Fact]
    public async Task a_rooms_workspace_installs_a_venv_and_node_modules_into_its_volume_without_sudo()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MESHSTEAD_TEST_NETWORK") == "1", SkipReason);

        // The premises: no sudo, no new privileges, a writable root whose system folders (pip's two among them) the agent cannot write.
        var premises = await Run("""
sudo -n true 2>/dev/null && echo sudo-works || echo no-sudo
grep '^NoNewPrivs:' /proc/self/status | tr -d '\t'
awk '$2 == "/" { split($4, o, ","); print "root " o[1] }' /proc/mounts
id -u
for d in /usr/local/bin "$(python3 -I -S -c 'import sysconfig; print(sysconfig.get_path("purelib"))')"; do test -w "$d" && echo "writable $d"; done
true
""");
        premises.Stdout.ShouldBe("no-sudo\nNoNewPrivs:1\nroot rw\n10001\n", Describe(premises));

        // A venv under /workspace, and its pip installs a wheel built here into it.
        var venv = await Run("""
set -e
python3 -m venv /workspace/v
/workspace/v/bin/pip --version
mkdir -p /workspace/w && cd /workspace/w
python3 - <<'PY'
import zipfile
with zipfile.ZipFile('owroom-1.0-py3-none-any.whl', 'w') as z:
    z.writestr('owroom.py', 'answer = 42\n')
    z.writestr('owroom-1.0.dist-info/METADATA', 'Metadata-Version: 2.1\nName: owroom\nVersion: 1.0\n')
    z.writestr('owroom-1.0.dist-info/WHEEL', 'Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n')
    z.writestr('owroom-1.0.dist-info/RECORD', '')
PY
/workspace/v/bin/pip install -q --no-index ./owroom-1.0-py3-none-any.whl
/workspace/v/bin/python -c 'import owroom; print("venv import", owroom.answer, owroom.__file__)'
""", seconds: 120);
        venv.ExitCode.ShouldBe(0, Describe(venv));
        venv.Stdout.ShouldContain(" from /workspace/v/lib/python3", Case.Sensitive, Describe(venv));
        venv.Stdout.ShouldContain("venv import 42 /workspace/v/lib/python3", Case.Sensitive, Describe(venv));

        // A package packed here, installed into a project's node_modules under /workspace.
        var npm = await Run("""
set -e
mkdir -p /workspace/pkg /workspace/app
cd /workspace/pkg
printf '{"name":"owroomtool","version":"1.0.0","main":"index.js"}' > package.json
printf 'module.exports = "tool loads";\n' > index.js
npm pack --silent
cd /workspace/app
npm init -y >/dev/null
npm install --no-audit --no-fund --offline /workspace/pkg/owroomtool-1.0.0.tgz >/dev/null
node -e 'console.log(require("owroomtool"), require.resolve("owroomtool"))'
""", seconds: 120);
        npm.ExitCode.ShouldBe(0, Describe(npm));
        npm.Stdout.ShouldContain("tool loads /workspace/app/node_modules/owroomtool/index.js", Case.Sensitive, Describe(npm));
    }

    private Task<RunResult> Run(string script, int seconds = 30) =>
        PodmanFixture.Bash(_runner, _key, "export PYTHONNOUSERSITE=1\n" + script, seconds);

    private static string Describe(RunResult run) =>
        $"exit {run.ExitCode} ({run.End})\n--- stdout ---\n{run.Stdout}\n--- stderr ---\n{run.Stderr}";
}
