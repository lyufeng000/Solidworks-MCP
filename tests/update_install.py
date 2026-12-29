"""Two real SW 2026 packages, isolated entry and Skill. Never invoke a modeling tool or edit user settings."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import uuid
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "skills/solidworks/scripts/update.ps1"
PS = ["pwsh", "-NoProfile", "-NonInteractive"]
ENV = dict(os.environ, SW_CLI_PIPE="update-test-" + uuid.uuid4().hex)


def run(*args, failure=False, env=ENV):
    cp = subprocess.run(list(map(str, args)), cwd=ROOT, encoding="utf-8", errors="replace",
                        capture_output=True, env=env, timeout=300)
    if (cp.returncode != 0) != failure:
        raise AssertionError(f"{args}\n{cp.stdout}\n{cp.stderr}")
    return cp.stdout


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def package(folder, mode):
    pkg, = folder.glob(f"SolidworksCli-v*-sw2026-win-x64-{mode}.zip")
    assert digest(pkg) == Path(str(pkg) + ".sha256").read_text().split()[0]
    return pkg


def install(root, old):
    app, bin_dir, skill = root / "app", root / "bin", root / "agent/solidworks"
    run(*PS, "-File", old.parent / "install-remote.ps1", "-FromZip", old,
        "-AppDir", app, "-BinDir", bin_dir, "-SkipPathUpdate", "-SkillTarget", skill)
    return app, bin_dir, skill


def update(bin_dir, *args, failure=False, script=SCRIPT):
    value = json.loads(run(*PS, "-File", script, "-BinDir", bin_dir, *args, failure=failure))
    assert value["ok"] != failure, value
    return value


def cli(bin_dir, *args, failure=False):
    value = json.loads(run(bin_dir / "sw.exe", "update", *args, failure=failure))
    assert value["ok"] != failure, value
    return value


def held_session(bin_dir, pkg):
    # A real initialized stdio server must remain live, even while the updater is invoked.
    with subprocess.Popen([bin_dir / "sw.exe", "mcp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL, env=ENV) as p:
        try:
            p.stdin.write(b'{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18",'
                          b'"capabilities":{},"clientInfo":{"name":"isolation","version":"1.0"}}}\n')
            p.stdin.flush()
            assert "serverInfo" in json.loads(p.stdout.readline())["result"]
            res = update(bin_dir, "apply", "-FromZip", pkg, "-SkipSkill")
            assert res["nextAction"] == "wait_until_idle" and res["activeTasks"] > 0, res
            assert p.poll() is None
            p.stdin.write(b'{"jsonrpc":"2.0","method":"notifications/initialized"}\n'
                          b'{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}\n')
            p.stdin.flush()
            assert len(json.loads(p.stdout.readline())["result"]["tools"]) == 91
        finally:
            p.stdin.close()
            p.wait(timeout=20)
    print("PASS live stdio deferred, 91 tools still discoverable")


def activation_fault(root, bin_dir, skill, pkg, crash):
    # Instrument only the test copy at the real post-switch probe. No fault flag in shipped code.
    source = SCRIPT.read_text(encoding="utf-8")
    line = "if (!$Next.legacy) { $null = Test-Installation $Next $launcher }"
    assert source.count(line) == 1
    fault = root / "fault.ps1"
    fault.write_text(source.replace(line, "exit 57" if crash else "throw 'test doctor failed'"), encoding="utf-8")
    cfg = bin_dir / "sw.cfg"
    before = cfg.read_bytes(), digest(skill / "SKILL.md")
    args = ["apply", "-FromZip", pkg, "-SkillTarget", skill]
    if crash:
        run(*PS, "-File", fault, "-BinDir", bin_dir, *args, failure=True)
        assert cfg.read_bytes() != before[0] and update(bin_dir, "status")["nextAction"] == "recover"
        result = update(bin_dir, *args)
        assert result["nextAction"] == "retry"
    else:
        result = update(bin_dir, *args, script=fault, failure=True)
        assert "test doctor failed" in result["error"], result
    assert result["rolledBack"] and before == (cfg.read_bytes(), digest(skill / "SKILL.md"))
    print("PASS", "interrupted transaction recovery" if crash else "post-activation rollback", "including managed Skill")


def remote(bin_dir, pkg, operation, bad=""):
    # Mock only GitHub transport. Every package byte, install, check and activation is real.
    mock = r"""
function Invoke-RestMethod($Uri,$Headers,$TimeoutSec) {
    if ($env:BAD -eq 'offline') { throw 'offline' }
    if ($Uri -ne 'https://api.github.com/repos/lyufeng000/Solidworks-MCP/releases?per_page=100') { throw $Uri }
    $name = [IO.Path]::GetFileName($env:PKG)
    $tag = $name.Split('-')[1]
    $url = "https://github.com/lyufeng000/Solidworks-MCP/releases/download/$tag/$name"
    if ($env:BAD -eq 'host') { $url = 'https://example.invalid/unknown' }
    $assets = @(@{name=$name;browser_download_url=$url})
    if ($env:BAD -ne 'missing') { $assets += @{name="$name.sha256";browser_download_url="$url.sha256"} }
    @(@{tag_name='v98.0.0';draft=$true;assets=$assets},@{tag_name='v99.0.0';prerelease=$true;assets=$assets},
      @{tag_name=$tag;assets=$assets})
}
function Invoke-WebRequest($Uri,$OutFile,$Headers,$TimeoutSec) {
    if ($Uri.EndsWith('.sha256')) { [IO.File]::Copy("$env:PKG.sha256",$OutFile) }
    elseif ($Uri.EndsWith('.zip')) { [IO.File]::Copy($env:PKG,$OutFile) }
    else { throw 'unexpected download' }
}
& $env:SCRIPT -BinDir $env:BIN -Action $env:OPERATION -SkipSkill
if ($LASTEXITCODE) { exit $LASTEXITCODE }
"""
    env = dict(ENV, BIN=str(bin_dir), PKG=str(pkg), OPERATION=operation, BAD=bad, SCRIPT=str(SCRIPT))
    return json.loads(run(*PS, "-Command", mock, env=env, failure=bad in ("host", "offline")))


def check_remote(bin_dir, pkg):
    update(bin_dir, "policy", "-Policy", "notify")
    assert remote(bin_dir, pkg, "check", "missing")["nextAction"] == "no_compatible_release"
    assert "asset URL" in remote(bin_dir, pkg, "check", "host")["error"]
    assert remote(bin_dir, pkg, "check", "offline")["ok"] is False
    res = remote(bin_dir, pkg, "check")
    assert not res["cached"] and res["updateAvailable"] and res["nextAction"] == "apply_update", res
    assert update(bin_dir, "check", "-IfDue")["cached"]
    assert update(bin_dir, "agent")["nextAction"] == "none"
    update(bin_dir, "policy", "-Policy", "manual")
    assert update(bin_dir, "agent")["nextAction"] == "manual"
    update(bin_dir, "policy", "-Policy", "auto")
    result = remote(bin_dir, pkg, "agent")
    assert result["requiresMcpReconnect"] and result["verifiedToolCount"] == 91, result
    assert cli(bin_dir, "rollback")["policy"] == "manual"
    print("PASS GitHub fixture, no assets, origin, offline, cache, manual, notify, auto, rollback")


def exercise(root, old, pkg, extended):
    app, bin_dir, skill = install(root, old)
    previous = old.name.split("-")[1][1:]
    candidate = pkg.name.split("-")[1][1:]
    cfg = bin_dir / "sw.cfg"
    original = cfg.read_bytes(), digest(bin_dir / "sw.exe"), digest(skill / "SKILL.md")
    note = app / "user.txt"
    note.write_text("preserve")
    assert update(bin_dir, "status")["installedVersion"] == previous
    plan = update(bin_dir, "plan", "-FromZip", pkg)
    assert plan["updateAvailable"] and plan["packageSha256"] == digest(pkg)
    assert original[0] == cfg.read_bytes()
    if extended:
        assert "SHA-256" in update(bin_dir, "apply", "-FromZip", pkg, "-ExpectedSha256", "0"*64,
                                    "-SkipSkill", failure=True)["error"]
        evil = root / pkg.name
        with zipfile.ZipFile(evil, "w") as z:
            z.writestr("../invalid.txt", "must not escape")
        assert "path" in update(bin_dir, "plan", "-FromZip", evil, "-ExpectedSha256",
                                digest(evil), failure=True)["error"].lower()
        assert not (root / "invalid.txt").exists()
        cfg.write_bytes(original[0] + b"# edited\r\n")
        update(bin_dir, "apply", "-FromZip", pkg, "-SkipSkill", failure=True)
        cfg.write_bytes(original[0])
        lock = r"""
$gate = [IO.File]::Open("$env:BIN.sw-update\lock",'OpenOrCreate','ReadWrite','None')
try { & $env:SCRIPT status -BinDir $env:BIN; & $env:SCRIPT policy -BinDir $env:BIN -Policy auto }
finally { $gate.Dispose() }
exit $LASTEXITCODE
"""
        busy = run(*PS, "-Command", lock, failure=True, env=dict(ENV, BIN=str(bin_dir), SCRIPT=str(SCRIPT)))
        assert json.loads(busy.splitlines()[-1])["nextAction"] == "retry"
        print("PASS pin mismatch, path traversal, modified entry and concurrent writer refused")
        held_session(bin_dir, pkg)
        activation_fault(root, bin_dir, skill, pkg, False)
        activation_fault(root, bin_dir, skill, pkg, True)
        check_remote(bin_dir, pkg)

    applied = update(bin_dir, "apply", "-FromZip", pkg, "-SkillTarget", skill)
    assert applied["verifiedToolCount"] == 91 and applied["requiresMcpReconnect"], applied
    current = Path(applied["activeDirectory"])
    assert current != app and (app / "server/SolidworksMcp.dll").exists()
    assert digest(bin_dir / "sw.exe") == original[1] and applied["syncedSkills"] == [str(skill)]
    assert digest(skill / "SKILL.md") == digest(current / "skills/solidworks/SKILL.md") != original[2]
    doc = cli(bin_dir, "status")
    assert doc["cliVersion"] == doc["mcpVersion"] == doc["skillVersion"] == candidate
    assert doc["installedMode"] in pkg.name and doc["previousVersion"] == previous
    assert cli(bin_dir, "history")["history"][-1]["to"] == "v"+candidate
    assert "Version" in cli(bin_dir, "check", "--version", "not-a-tag", failure=True)["error"]
    assert cli(bin_dir, "apply", "--from-zip", pkg, "--skip-skill")["nextAction"] == "none"
    assert "Downgrade" in cli(bin_dir, "apply", "--from-zip", old, "--skip-skill", failure=True)["error"]
    if extended:
        assert cli(bin_dir, "cleanup")["removed"] and current.exists() and note.exists()
        (current / "server/SolidworksMcp.dll").unlink()
        assert update(bin_dir, "status")["damaged"]
        fixed = update(bin_dir, "repair", "-FromZip", pkg, "-SkillTarget", skill)
        assert fixed["installedVersion"] == candidate and fixed["previousVersion"] == previous, fixed
        assert cli(bin_dir, "status")["cliVersion"] == candidate
        print("PASS cleanup, standalone repair of a missing DLL and previous-version retention")
    assert cli(bin_dir, "rollback")["installedVersion"] == previous
    assert original == (cfg.read_bytes(), digest(bin_dir / "sw.exe"), digest(skill / "SKILL.md"))
    assert note.read_text() == "preserve"
    print("PASS", pkg.name, "side-by-side apply, tool inventory, CLI, Skill, history and manual rollback")

    if not extended:
        # The active slot uninstaller must resolve its own fixed entry, never the user's default bin.
        changed = update(bin_dir, "apply", "-FromZip", pkg, "-SkillTarget", skill)
        slot = Path(changed["activeDirectory"])
        run(*PS, "-File", slot / "uninstall.ps1", "-BinDir", bin_dir, "-SkillTarget", skill, "-NoPause")
        assert not cfg.exists() and not skill.exists() and note.exists()
        assert not json.loads((root / "bin.sw-update/state.json").read_text()).get("currentHash")
        print("PASS versioned uninstall leaves the original directory intact")

    if extended:
        # A pre-receipt source installation cannot have history from another deployment.
        app, bin_dir, skill = install(root / "legacy", old)
        cfg = bin_dir / "sw.cfg"
        note = app / "user.txt"
        note.write_text("keep")
        # Reconstruct a pre-receipt source-style entry using the previous genuine DLL, shim and Skill.
        (app / ".solidworks-managed.json").unlink()
        (app / "distribution-manifest.json").unlink()
        (app / "server/SolidworksMcp.exe").write_bytes(b"legacy apphost placeholder, never run")
        lines = cfg.read_text().splitlines()
        lines[0] = "# Auto-generated by scripts/install-cli.ps1"
        lines.append(f"TARGET_EXE={app}/server/SolidworksMcp.exe".replace("/", "\\"))
        legacy = ("\r\n".join(lines)+"\r\n").encode()
        cfg.write_bytes(legacy)
        assert update(bin_dir, "status")["legacy"]
        res = update(bin_dir, "apply", "-FromZip", pkg, "-SkipSkill", failure=True)
        assert res["nextAction"] == "confirm_migration" and legacy == cfg.read_bytes()
        (skill / "note.txt").write_text("keep")
        migrated = update(bin_dir, "apply", "-Migrate", "-FromZip", pkg, "-SkillTarget", skill)
        assert migrated["skippedSkills"] == [str(skill)] and not migrated["legacy"]
        assert cli(bin_dir, "rollback")["legacy"]
        assert cfg.read_bytes() == legacy and note.exists() and (skill / "note.txt").read_text() == "keep"
        (app / "bin/sw.exe").write_bytes(b"mismatch")
        update(bin_dir, "apply", "-Migrate", "-FromZip", pkg, "-SkipSkill", failure=True)
        assert cfg.read_bytes() == legacy
        print("PASS legacy fixture opt-in, unmanaged files, modified Skill, rollback and unknown entry refusal")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("packages", type=Path)
    parser.add_argument("--previous-packages", type=Path, required=True)
    parser.add_argument("--lite-only", action="store_true")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("Assertions must be enabled")
    for mode in (["lite"] if args.lite_only else ["lite", "standalone"]):
        old = package(args.previous_packages.resolve(), "lite")
        pkg = package(args.packages.resolve(), mode)
        with tempfile.TemporaryDirectory(prefix="sw 更新 ") as name:
            exercise(Path(name), old, pkg, mode == "lite")


if __name__ == "__main__":
    main()
