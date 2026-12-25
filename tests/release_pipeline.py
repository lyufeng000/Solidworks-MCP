"""Offline checks of the release gate. Temporary synthetic data is never release evidence."""
import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path


def main():
    root = Path(__file__).resolve().parents[1]
    binary = root / "artifacts/server/SolidworksMcp.dll"
    sha = hashlib.sha256(binary.read_bytes()).hexdigest()
    schema = json.loads((root / "docs/tool-schema.json").read_text(encoding="utf8"))
    suites = json.loads((root / "scripts/suites.json").read_text(encoding="utf8"))
    with tempfile.TemporaryDirectory() as directory:
        base = Path(directory)

        def save(name, data):
            path = base / name
            path.parent.mkdir(exist_ok=True, parents=True)
            path.write_text(json.dumps(data), encoding="utf8")

        def run(script, expected, *args):
            cp = subprocess.run([sys.executable, str(root / "scripts" / script), "--results", str(base), *args],
                                capture_output=True, text=True, encoding="utf8", errors="replace")
            if cp.returncode != expected:
                raise AssertionError(cp.stderr)

        save("tool-schema.json", schema)
        for idx, suite in enumerate(suites):
            calls = [{"tool":t["name"], "isError":False} for t in schema["tools"][idx::len(suites)]]
            save(f"{suite}/result.json", dict(binarySha256=sha, calls=calls, success=True, checks=[dict(passed=True)]))
        cases = lambda n: [dict(passed=True)] * n
        save("occt-precision.json", dict(strictVolumePassed=True, geometryChecksPassed=True,
             advancedCases=cases(5), guidedCases=cases(7), analyticVariants=cases(9)))
        save("occt-freeform.json", dict(passed=True, cases=cases(14)))
        run("collect-verification.py", 0, "--output", str(base/"summary.json"))
        run("audit-release.py", 0)
        report = json.loads((base/"summary.json").read_text(encoding="utf8"))
        print("PASS synthetic release gate", len(schema["tools"]), len(suites))
        for key in ["directSuccessfulTools", "suites"]:
            original = report[key][0]
            report[key][0] = report[key][-1]
            save("summary.json",report)
            run("audit-release.py", 1)
            report[key][0] = original
            print("PASS duplicate rejected",key)
        save("summary.json",report)
        save(suites[0]+"/result.json",{})
        run("audit-release.py",1)
        print("PASS modified artifact rejected")


if __name__ == "__main__":
    main()
