"""Exercise actual packaged CLI installs on a registered SW host, without starting SOLIDWORKS."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
SKILL = ROOT / "skills/solidworks"
SETUP = SKILL / "scripts/setup.ps1"


def run(*args, failure=False, env=None, cwd=ROOT):
    cp = subprocess.run(list(map(str, args)), cwd=cwd, encoding="utf-8", errors="replace",
                        capture_output=True, env=env, timeout=180)
    if (cp.returncode != 0) != failure:
        raise AssertionError(f"{args}\n{cp.stdout}\n{cp.stderr}")
    return cp.stdout


def verify(pkg, tmp, online=False):
    with zipfile.ZipFile(pkg) as archive:
        for name in archive.namelist():
            path = name.lower()
            assert not path.startswith("evidence/") and not path.endswith(".pdb"), name
            assert not Path(path).name.startswith("solidworks.interop."), name
        dll = archive.read("server/SolidworksMcp.dll")
        assert b"solidworksmcp.pdb" not in dll.lower(), "Release DLL contains a PDB reference"
    def host_snapshot():
        return {str(p): (p.stat().st_mtime_ns, p.stat().st_size)
                for base in (".agents", ".codex", ".gemini/config", ".claude", ".cursor")
                for p in (Path.home() / base / "skills/solidworks").rglob("*") if p.is_file()}
    before = host_snapshot()
    app, bin_dir = tmp / "app", tmp / "bin"
    exe = bin_dir / "sw.exe"
    host = tmp / "host/skills/solidworks"
    options = ["-BinDir", bin_dir, "-AppDir", app, "-SkipPathUpdate"]
    ps = ["pwsh", "-NoProfile", "-File"]
    setup = [*ps, SETUP, "-Json", *options]
    args = [*setup, "-Install", "-FromZip", pkg]
    state = json.loads(run(*setup, "-Check"))
    assert state["nextAction"] == "install_cli" and not state["ready"] and not app.exists()
    assert not bin_dir.exists()
    # An unknown command is neither invoked for doctor nor replaced during installation.
    bin_dir.mkdir()
    exe.write_bytes(b"not a managed launcher")
    unowned = json.loads(run(*setup, "-Check"))
    assert not unowned["ready"]
    assert not json.loads(run(*args, failure=True))["ok"]
    assert exe.read_bytes() == b"not a managed launcher" and not app.exists()
    exe.unlink()
    bin_dir.rmdir()
    assert not json.loads(run(*args, "-ExpectedSha256", "0"*64, failure=True))["ok"]
    assert not json.loads(run(*args, "-Version", "v99.0.0", failure=True))["ok"]
    assert not app.exists()
    assert json.loads(run(*setup, "-Check", "-TargetYear", "2024", failure=True))["ok"] is False
    if online:
        # Stand in only for GitHub transport. All checksum, extraction and install logic runs.
        env = dict(os.environ, SW_TEST_ZIP=str(pkg), SW_TEST_SETUP=str(SETUP),
                   SW_TEST_BIN=str(bin_dir), SW_TEST_APP=str(app))
        mock = """
function Invoke-RestMethod($Uri, $Headers, $TimeoutSec) {
    $name = [IO.Path]::GetFileName($env:SW_TEST_ZIP)
    $tag = ($name -split '-')[1]
    if (!$Uri.EndsWith("/releases/tags/$tag")) { throw "Unexpected tag URL $Uri" }
    $assets = @(@{name=$name; browser_download_url='test:zip'})
    if (!$env:SW_TEST_NO_HASH) { $assets += @{name="$name.sha256"; browser_download_url='test:sha'} }
    @{tag_name=$tag; assets=$assets}
}
function Invoke-WebRequest($Uri, $OutFile, $Headers, $TimeoutSec) {
    if ($Uri -eq 'test:sha') { Copy-Item -LiteralPath "$env:SW_TEST_ZIP.sha256" -Destination $OutFile }
    elseif ($Uri -eq 'test:zip') { Copy-Item -LiteralPath $env:SW_TEST_ZIP -Destination $OutFile }
    else { throw 'Unexpected download' }
}
& $env:SW_TEST_SETUP -Install -Json -BinDir $env:SW_TEST_BIN -AppDir $env:SW_TEST_APP -SkipPathUpdate -Mode lite
"""
        cmd = ["pwsh", "-NoProfile", "-Command", mock]
        fail = json.loads(run(*cmd, env=dict(env, SW_TEST_NO_HASH="1"), failure=True))
        assert "Missing SHA-256" in fail["error"] and not app.exists(), fail
        installed = json.loads(run(*cmd, env=env))
    else:
        installed = json.loads(run(*args))
    assert installed["ready"] and installed["cli"]["passed"] and installed["cli"]["bundleVersion"] == state["skill"]["version"]
    assert before == host_snapshot(), "Skill-first install modified a global host"
    assert json.loads(run(*setup, "-Check", "-Version", "v99.0.0"))["nextAction"] == "update_cli"
    assert json.loads(run(*setup, "-Check", "-Version", "v0.0.1"))["nextAction"] == "update_skill"
    assert json.loads(run(*setup, "-Install", "-Version", "v0.0.1", failure=True))["nextAction"] == "update_skill"
    stamp = (bin_dir / "sw.cfg").stat().st_mtime_ns
    assert json.loads(run(*args))["ready"] and (bin_dir / "sw.cfg").stat().st_mtime_ns == stamp
    doctor = json.loads(run(exe, "doctor"))["data"]
    assert doctor["cli"]["privateRuntime"] == ("standalone" in pkg.name)
    assert not doctor["startsSolidworks"] and not host.exists()
    def skill(action, target=host, *more):
        return json.loads(run(exe, "skill", action, "--target", target, *more))["data"]
    host.mkdir(parents=True)
    (host / "SKILL.md").write_text("third-party", encoding="utf8")
    assert skill("install")["skipped"][0]["action"] == "external"
    assert skill("sync", host, "--adopt")["skipped"][0]["action"] == "adopt_mismatch"
    assert skill("uninstall")["removed"][0]["skippedReason"] == "external"
    assert (host / "SKILL.md").read_text() == "third-party"
    (host / "SKILL.md").unlink()
    assert skill("install")["synced"][0]["action"] == "installed"
    assert skill("sync")["synced"][0]["action"] == "unchanged"
    link = tmp / "link"
    run(*ps[:2], "-Command", "New-Item -ItemType Junction -Path $env:SW_LINK -Target $env:SW_TARGET",
        env=dict(os.environ, SW_LINK=str(link), SW_TARGET=str(host)))
    assert skill("sync", link)["skipped"][0]["action"] == "linked"
    assert not skill("uninstall", link)["removed"][0]["removed"]
    assert skill("sync", f"{host},{link}")["synced"][1]["deduplicated"]
    link.rmdir()
    note = host / "notes.md"
    note.write_text("preserve me", encoding="utf8")
    assert skill("sync")["skipped"][0]["action"] == "modified"
    assert not skill("uninstall")["removed"][0]["removed"] and note.read_text() == "preserve me"
    note.unlink()
    assert skill("uninstall")["removed"][0]["removed"] and not host.exists()
    assert skill("uninstall")["removed"] == []
    # Release entry point and source wrapper both support -FromZip and a single explicit host.
    entry = pkg.parent / "install-remote.ps1" if online else ROOT / "scripts/install-remote.ps1"
    run(*ps, entry, "-FromZip", pkg, "-SkillTarget", host, *options)
    assert (host / "scripts/setup.ps1").read_bytes() == SETUP.read_bytes()
    run(*ps, ROOT / "deployment/bundle-uninstall.ps1", "-AppDir", app, "-BinDir", bin_dir,
        "-SkillTarget", host, "-NoPause", cwd=app)
    assert not host.exists() and not exe.exists()
    # Windows may hold the working directory open until pwsh exits.
    if app.exists():
        assert not list(app.iterdir()), "managed files left behind on uninstall"
        app.rmdir()

    # Force a real reinstall and invoke the installed uninstaller from AppDir itself.
    run(*ps, entry, "-FromZip", pkg, "-SkillTarget", host, *options)
    protected = [app/"notes.txt", app/"server/manual.txt", app/"skills/solidworks/notes.md",
                 tmp/"app-other"/"notes.txt", bin_dir/"user-command.cmd"]
    for item in protected:
        item.parent.mkdir(parents=True, exist_ok=True)
        item.write_bytes(b"unrelated")
    # Synthetic obsolete-file fixture. verify_upgrade separately uses two real packages.
    managed_path = app / ".solidworks-managed.json"
    managed = json.loads(managed_path.read_text(encoding="utf-8"))
    obsolete = app / "server/legacy-obsolete.txt"
    obsolete.write_bytes(b"old-version-file")
    managed["files"]["server/legacy-obsolete.txt"] = hashlib.sha256(obsolete.read_bytes()).hexdigest()
    upgrade_target = app / "AGENT_DEPLOYMENT.md"
    original_doc = upgrade_target.read_bytes()
    upgrade_target.write_bytes(b"previous-version-doc")
    managed["files"]["AGENT_DEPLOYMENT.md"] = hashlib.sha256(upgrade_target.read_bytes()).hexdigest()
    managed_path.write_text(json.dumps(managed, ensure_ascii=False, indent=2), encoding="utf-8")
    run(*ps, entry, "-FromZip", pkg, "-SkipSkill", *options)
    assert not obsolete.exists(), "Cross-version upgrade left obsolete managed file behind"
    assert upgrade_target.read_bytes() == original_doc, "Cross-version upgrade did not update managed file"
    assert all(item.read_bytes() == b"unrelated" for item in protected)
    # Tampered managed file or config must block overwrite without destroying user edits.
    cfg_path = bin_dir / "sw.cfg"
    saved_cfg = cfg_path.read_bytes()
    cfg_path.write_bytes(saved_cfg + b"# user-edit\r\n")
    run(*ps, entry, "-FromZip", pkg, "-SkipSkill", *options, failure=True)
    assert cfg_path.read_bytes() == saved_cfg + b"# user-edit\r\n"
    cfg_path.write_bytes(saved_cfg)
    # Invoke installed uninstaller with CWD inside AppDir itself (must succeed cleanly).
    run(*ps, app/"uninstall.ps1", "-AppDir", app, "-BinDir", bin_dir, "-SkillTarget", host, "-NoPause", cwd=app)
    assert not exe.exists() and not (app/"server/SolidworksMcp.dll").exists()
    assert all(item.read_bytes() == b"unrelated" for item in protected)

    # Unknown legacy installation without ownership manifest must be refused by both install and uninstall.
    legacy_app, legacy_bin = tmp / "legacy-app", tmp / "legacy-bin"
    (legacy_app / "server").mkdir(parents=True)
    (legacy_app / "server/SolidworksMcp.dll").write_bytes(b"legacy-dll")
    legacy_bin.mkdir(parents=True)
    (legacy_bin / "sw.exe").write_bytes(b"legacy-exe")
    (legacy_bin / "sw.cfg").write_text(f"# Auto-generated by Solidworks CLI installer\r\nAPP_DIR={legacy_app}\r\n", encoding="utf-8")
    run(*ps, entry, "-FromZip", pkg, "-SkipSkill", "-AppDir", legacy_app, "-BinDir", legacy_bin, "-SkipPathUpdate", failure=True)
    run(*ps, ROOT / "deployment/bundle-uninstall.ps1", "-AppDir", legacy_app, "-BinDir", legacy_bin, "-KeepSkill", "-NoPause", failure=True)
    assert (legacy_app / "server/SolidworksMcp.dll").read_bytes() == b"legacy-dll"
    assert (legacy_bin / "sw.exe").read_bytes() == b"legacy-exe"

    # Reparse point (including dangling junction) must be refused before any write.
    junc_target = tmp / "junc-target"
    junc_target.mkdir()
    junc_app = tmp / "junc-app"
    run(*ps[:2], "-Command", "New-Item -ItemType Junction -Path $env:SW_J -Target $env:SW_T | Out-Null",
        env=dict(os.environ, SW_J=str(junc_app), SW_T=str(junc_target)))
    run(*ps, entry, "-FromZip", pkg, "-SkipSkill", "-AppDir", junc_app, "-BinDir", tmp / "junc-bin", "-SkipPathUpdate", failure=True)
    junc_target.rmdir()  # Now dangling!
    run(*ps, entry, "-FromZip", pkg, "-SkipSkill", "-AppDir", junc_app, "-BinDir", tmp / "junc-bin", "-SkipPathUpdate", failure=True)
    junc_app.rmdir()
    print("PASS", pkg.name, "GitHub transport fixture" if online else "local ZIP", "install, upgrade, tamper, reparse, protection, uninstall")


def verify_upgrade(previous, candidate, tmp):
    """Exercise actual old and new installers without modifying user PATH or connected skills."""
    app, bin_dir = tmp / 'app', tmp / 'bin'
    ps = ["pwsh", "-NoProfile", "-File"]
    args = ["-AppDir", app, "-BinDir", bin_dir, "-SkipPathUpdate", "-SkipSkill"]
    def install(pkg):
        with zipfile.ZipFile(pkg) as archive:
            manifest = json.loads(archive.read("distribution-manifest.json").decode("utf-8-sig"))
        digest = hashlib.sha256(pkg.read_bytes()).hexdigest()
        assert digest == Path(str(pkg) + '.sha256').read_text(encoding="utf-8-sig").split()[0].lower()
        run(*ps, pkg.parent / "install-remote.ps1", "-FromZip", pkg, *args)
        for name in ("bin/sw.exe", "server/SolidworksMcp.dll", "server/SolidworksMcp.BridgeAddin.dll"):
            assert hashlib.sha256((app / name).read_bytes()).hexdigest() == manifest["files"][name].lower(), name
        doctor = json.loads(run(bin_dir / "sw.exe", "doctor"))
        assert doctor["ok"] and doctor["data"]["passed"]
        assert doctor["data"]["cli"]["version"] == manifest["bundleVersion"]
        return manifest["bundleVersion"]
    before = install(previous)
    note = app / "server/用户文件.txt"
    note.write_bytes(b"keep")
    after = install(candidate)
    assert tuple(map(int, before.split('.'))) < tuple(map(int, after.split('.')))
    assert note.read_bytes() == b"keep"
    run(*ps, app / "uninstall.ps1", "-AppDir", app, "-BinDir", bin_dir, "-KeepSkill", "-NoPause")
    assert not (app / "server/SolidworksMcp.dll").exists() and not (bin_dir / "sw.exe").exists()
    assert note.read_bytes() == b"keep"
    print("PASS packaged upgrade", previous.name, "->", candidate.name, "and uninstall")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("packages", type=Path, help="pack-release.ps1 output containing both modes")
    parser.add_argument("--year", type=int, choices=(2026,), default=2026)
    parser.add_argument("--previous-packages", type=Path, help="trusted earlier SW 2026 package directory")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("Python assertions are required")
    folder = args.packages.resolve()
    assert hashlib.sha256(SETUP.read_bytes()).hexdigest() in (ROOT/"scripts/install-remote.ps1").read_text(encoding="utf8")
    with zipfile.ZipFile(next(folder.glob("solidworks-skill-*.zip"))) as archive:
        for path in SKILL.rglob("*"):
            if path.is_file():
                assert archive.read("solidworks/" + path.relative_to(SKILL).as_posix()) == path.read_bytes()
    print("PASS portable Skill archive and bootstrap pin")
    for mode in ("lite", "standalone"):
        pkg, = folder.glob(f"SolidworksCli-*-sw{args.year}-win-x64-{mode}.zip")
        with tempfile.TemporaryDirectory(prefix="sw install 目录 ") as temp:
            verify(pkg, Path(temp), mode == "lite")
        if args.previous_packages:
            previous, = args.previous_packages.resolve().glob(f"SolidworksCli-*-sw{args.year}-win-x64-{mode}.zip")
            with tempfile.TemporaryDirectory(prefix="sw upgrade 目录 ") as temp:
                verify_upgrade(previous, pkg, Path(temp))


if __name__ == "__main__":
    main()
