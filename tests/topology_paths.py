"""Exercise all three native topology solve paths in an isolated, licensed instance."""
import argparse
import os
from pathlib import Path

from real_helpers import Scenario


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if not os.getenv("SW_TEST_PROCESS_ID"):
        parser.error("SW_TEST_PROCESS_ID must select a dedicated instance")
    with Scenario(args.dll, args.output.resolve()) as s:
        if s.before:
            raise RuntimeError("Topology tests require an empty instance")
        tool = s.c.tool
        for route in ("normal", "advanced", "setup_and_run"):
            doc = s.new()
            tool("sw_sketch_begin", document=doc)
            tool("sw_sketch_entities", document=doc, entities=[
                {"kind": "rectangle", "start": [0, 0], "end": [20, 10]}])
            tool("sw_extrude", document=doc, sketch=s.full(doc), depthMm=80)
            fixed = s.planar(doc, 0, normal=-1)
            end = s.planar(doc, 80, normal=1)
            direction = next(f["handle"] for f in s.faces(doc) if f["normal"] and abs(f["normal"][1] - 1) < 1e-8)
            study = dict(document=doc, studyName="Topology_" + route)
            result = tool("sw_simulation_advanced", **study, mode="topology", elementSizeMm=7.5,
                          action="setup_and_run" if route == "setup_and_run" else "setup",
                          material={"name": "AISI 304"},
                          restraints=[{"kind": "fixed", "entities": [fixed]}],
                          loads=[{"kind": "force", "entities": [end], "direction": direction, "componentsN": [0, 0, -200]}],
                          options={"goal": "best_stiffness_to_weight", "reduceMassPercentage": 30, "maxIterations": 6})
            if route == "setup_and_run":
                run, results = result["run"], result["results"]
            else:
                cmd = "sw_simulation_run" if route == "normal" else "sw_simulation_advanced"
                params = {} if route == "normal" else dict(mode="topology", action="run")
                mesh = tool(cmd, **study, **params, elementSizeMm=7.5, solve=False)
                s.check(route + " 仅划分网格", mesh["meshed"] and not mesh["solved"] and mesh["mesh"]["nodeCount"] > 0)
                run = tool(cmd, **study, **params, elementSizeMm=7.5, solve=True)
                results = tool("sw_simulation_advanced", **study, mode="topology", action="results")
            data = results["advanced"]
            if s.connection["revision"] == "34.5.2":
                s.check(route + " 区分网格品质图和材料质量图",
                        data["materialMassPlotsFiltered"] and not data["solverConvergenceVerified"]
                        and any(p["plotType"] == 53 for p in data["plotSummaries"])
                        and [p["plotType"] for p in data["materialMassPlots"]] == [70],
                        [(p["name"], p["plotType"]) for p in data["plotSummaries"]])
            s.check(route + " 有原生步、质量图和位移", run["solved"] and run["runErrorCode"] == 0
                    and results["availableSteps"] > 0 and data["materialMassPlots"]
                    and data["displacementMm"]["max"] > 0,
                    {"steps": results["availableSteps"], "plotCount": len(data["materialMassPlots"]),
                     "maxDisplacementMm": data["displacementMm"]["max"]})
            s.close(doc)


if __name__ == "__main__":
    main()
