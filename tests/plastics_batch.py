"""Check a bound solid Plastics study via file-only MCP calls. Never launch SOLIDWORKS or a solver."""
import argparse
import codecs
import hashlib
import json
from pathlib import Path
import re

from mcp_client import Client


INPUTS = {"BC3", "BCM3", "CG3", "CPU", "exinfo3", "MAL", "MCH", "OP3", "PG3", "PRC", "PV3"}
STAGES = {"cfpw": ("Cool", "Packw", "Warp"), "fp": ("Packw",), "fpw": ("Packw", "Warp")}


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


def snapshot(folder):
    return {str(p.relative_to(folder)): (p.stat().st_mtime_ns, digest(p))
            for p in folder.rglob("*") if p.is_file()}


def expected_job(stem, install, stages):
    lines = []
    for name in STAGES[stages]:
        solver = install / "Software" / "E-Style" / (name + ".EXE")
        lines.append(f'"{stem}" 1@ "{install}\\\\" 2@|{solver}|1' + ("" if name == "Cool" else " *"))
    return codecs.BOM_UTF16_LE + ("\n".join(lines) + "\n----------\n").encode("utf-16-le")


def polymer(path):
    data = path.read_bytes()
    if data.startswith((codecs.BOM_UTF16_BE, codecs.BOM_UTF16_LE)):
        text = data.decode("utf-16")
    else:
        try:
            text = data.decode("utf-8-sig")
        except UnicodeDecodeError:
            text = data.decode("gb18030")
    name = re.search(r"^\s*Product_Name\s*=\s*([^|\r\n]+)", text, re.MULTILINE)
    assert name and name[1].strip()
    return name[1].strip()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument("--source", type=Path, required=True, help="Local .SLDPRT with an existing solid study and cooling channels")
    parser.add_argument("--configuration", required=True)
    parser.add_argument("--output", type=Path, required=True, help="New directory outside the source study")
    parser.add_argument("--template", type=Path, help="Optional original BatchSW cfpw task for this exact study, read only")
    args = parser.parse_args()
    model = args.source.resolve(strict=True)
    config = args.configuration
    assert model.suffix.lower() == ".sldprt" and config and config not in {".", ".."} and Path(config).name == config
    folder = model.with_suffix("") / config
    root = args.output.resolve()
    assert folder.is_dir() and not root.is_relative_to(folder.parent)
    before = snapshot(folder)
    model_hash = digest(model)
    template = args.template.read_bytes() if args.template else None
    material = polymer(folder / (config + ".MAL"))
    root.mkdir(parents=True)
    client = Client(args.dll.resolve(strict=True), root / "server.log")
    try:
        def study(**kwargs):
            return client.tool("sw_plastics_study", **kwargs)

        ref = dict(path=str(model), configuration=config)
        raw = study(action="preflight", stages="cfpw", **ref)
        assert raw["bound"] and raw["inputs"]["polymer"] == material and raw["gateRecord"] and raw["coolantInputs"] > 0
        assert raw["mesh"]["nodes"] > 0 and raw["mesh"]["elements"] > 0 and raw["mesh"]["channels"] > 0
        jobs = [dict(**ref, stages=stage, inputSha256=raw["inputSha256"]) for stage in STAGES]
        plan = study(action="batch", jobs=jobs)
        assert not plan["staged"] and not plan["nativeSubmitted"] and not plan["verifiedThisRun"]
        assert plan["count"] == len(jobs) and plan["replay"]["jobs"] == jobs
        assert study(**plan["replay"]) == plan
        install = Path(plan["install"])
        if template is not None:
            assert template == expected_job(folder / config, install, "cfpw")
        output = root / "batch"
        request = dict(**plan["replay"], outputDirectory=str(output), confirm=True)
        wrong = "F" * 64 if request["inputSha256"] != "F" * 64 else "0" * 64
        for bad in ({"confirm": False}, {"inputSha256": wrong}, {"jobs": jobs[::-1]},
                    {"jobs": [dict(jobs[0], inputSha256="bad")]}, {"jobs": [jobs[0], jobs[0]]},
                    {"jobs": [dict(jobs[0], extra="unsupported")]}, {"document": "invalid"},
                    {"path": str(model)}, {"configuration": config}):
            study(expect_error=True, **{**request, **bad})
            assert not output.exists() and not list(root.glob(".swp-*"))
        result = study(**request)
        assert result["staged"] and not result["nativeSubmitted"] and not result["verifiedThisRun"]
        assert result["inputSha256"] == plan["inputSha256"]
        assert json.loads((output / "batch.json").read_text("utf-8")) == result
        assert len(result["jobs"]) == len(jobs)
        for index, (spec, item) in enumerate(zip(jobs, result["jobs"])):
            target = output / f"{index+1:03d}"
            job = target / "SimpoeBatchSW.Job"
            assert item["index"] == index and item["stages"] == spec["stages"]
            assert item["inputSha256"] == raw["inputSha256"] and item["modelSha256"] == model_hash
            assert item["preflight"] == {**raw, "stages": spec["stages"]}
            assert item["layoutEvidence"] == ("observedTemplate" if spec["stages"] == "cfpw" else "staticMapping")
            assert not item["solverExecutionVerified"] and Path(item["jobPath"]) == job
            assert item["jobSha256"] == digest(job) and job.read_bytes() == expected_job(target / "case", install, spec["stages"])
            assert {entry["extension"] for entry in item["inputs"]} == INPUTS
            assert {path.name for path in target.iterdir()} == {job.name} | {"case." + ext for ext in INPUTS}
            for entry in item["inputs"]:
                original = folder / (config + "." + entry["extension"])
                copy = target / ("case." + entry["extension"])
                assert not copy.samefile(original) and copy.stat().st_size == entry["bytes"] == original.stat().st_size
                assert digest(original) == entry["sha256"] == digest(copy)
        staged = snapshot(output)
        study(expect_error=True, **request)
        assert staged == snapshot(output)
        assert study(**result["replay"]) == plan
        assert digest(model) == model_hash and snapshot(folder) == before
        if template is not None:
            assert args.template.read_bytes() == template
        evidence = dict(success=True, binarySha256=client.binary_sha256, calls=len(client.calls),
                        templateCompared=template is not None, sourceFilesUnchanged=len(before)+1,
                        material=material, batch=result)
        (root / "result.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f'PASS {len(client.calls)} calls, {len(jobs)} jobs, {material}, inputSha256={plan["inputSha256"]}')
    finally:
        client.stop()


if __name__ == "__main__":
    main()
