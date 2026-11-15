"""真实 MCP→COM→SOLIDWORKS Simulation 力学与热学端到端验收；对比解析解并验证异常拦截。"""
import argparse
import subprocess
import time
from pathlib import Path
from real_helpers import Scenario


def _process_alive(pid: int) -> bool:
    r = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"], capture_output=True, text=True)
    return str(pid) in (r.stdout or "")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--dll", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    args = p.parse_args()

    launched_pid = None
    try:
        with Scenario(args.dll, args.output.resolve()) as s:
            if s.connection.get("launchedBySession") and not s.before:
                launched_pid = s.connection.get("processId")

            # 1. 构造 20 x 10 x 100 mm 标准悬臂梁并核验几何
            d = s.new("part")
            s.c.tool("sw_sketch_begin", document=d)
            s.c.tool("sw_sketch_entities", document=d, entities=[
                {"kind": "rectangle", "start": [0, 0], "end": [20, 10]}
            ])
            sk = s.full(d)
            s.c.tool("sw_extrude", document=d, sketch=sk, depthMm=100, name="悬臂梁")
            s.validate(d, "悬臂梁", volume=20000, box=[0, 0, 0, 20, 10, 100])

            z0_face = s.planar(d, 0, normal=-1)
            z100_face = s.planar(d, 100, normal=1)
            top_face = next(
                f["handle"] for f in s.faces(d)
                if f["normal"] and abs(f["normal"][1] - 1.0) < 1e-8
            )

            # 2. 静力学 Case 1：轴向拉伸 (1000 N, AISI 304)
            # 解析伸长量：FL/(EA) = 1000 * 100 / (190000 * 200) = 0.0026316 mm
            s.c.tool(
                "sw_simulation_setup",
                document=d,
                studyName="轴向拉伸",
                action="create",
                analysisType="static",
                material={"name": "AISI 304"},
                restraints=[{"kind": "fixed", "entities": [z0_face]}],
                loads=[{"kind": "force", "entities": [z100_face], "valueN": 1000, "reverse": True}],
            )

            st1 = s.c.tool("sw_simulation", document=d, studyName="轴向拉伸")
            s.check("静力算例状态检查", st1["studyCount"] == 1 and len(st1["studies"][0]["loadsAndRestraints"]) == 2, st1)
            cw_ver = s.api(st1["cosmosWorks"]["ref"], "ICosmosWorks", "VersionNumber", operation="get")
            s.check("ICosmosWorks 通用 COM 读取版本号", bool(cw_ver) and str(cw_ver) == str(st1["versionNumber"]), cw_ver)

            run1 = s.c.tool("sw_simulation_run", document=d, studyName="轴向拉伸", elementSizeMm=4.0)
            s.check("轴向拉伸网格与求解", run1["meshed"] and run1["solved"] and run1["mesh"]["elementCount"] > 100, run1)

            plot1 = run1["plots"][0] if run1["plots"] else None
            res1 = s.c.tool(
                "sw_simulation_results",
                document=d,
                studyName="轴向拉伸",
                stressComponent="sz",
                displacementComponent="uz",
                reactionEntities=[z0_face],
                activatePlot=plot1,
            )
            expected_uz = 1000.0 * 100.0 / (190000.0 * 200.0)
            actual_uz = res1["displacementMm"]["max"]
            uz_rel_err = abs(actual_uz - expected_uz) / expected_uz
            s.check("轴向位移对比解析解 (<3%)", uz_rel_err < 0.03, {"actual": actual_uz, "expected": expected_uz, "relErr": uz_rel_err})

            rf1 = res1["reactionForces"]["selectedTotal"]
            s.check("轴向固定端支反力 Fz ≈ -1000 N", abs(rf1["fzN"] + 1000.0) < 5.0 and abs(rf1["resultantForceN"] - 1000.0) < 5.0, rf1)
            s.check("等效应变 ESTRN 范围有效", res1["strain"]["available"] and 1.5e-5 < res1["strain"]["max"] < 5e-5, res1["strain"])
            s.check("安全系数 FOS 有效且 >10", res1["factorOfSafety"]["available"] and res1["factorOfSafety"]["min"] > 10.0, res1["factorOfSafety"])
            s.capture(d, "sim-axial-plot")

            # 3. 静力学 Case 2：横向弯曲 (100 N 沿 -Y，定向力)
            # 欧拉-伯努利挠度：FL^3/(3EI) = 100 * 100^3 / (3 * 190000 * (20 * 10^3 / 12)) = 0.10526 mm
            s.c.tool(
                "sw_simulation_setup",
                document=d,
                studyName="横向弯曲",
                action="create",
                analysisType="static",
                material={"name": "AISI 304"},
                restraints=[{"kind": "fixed", "entities": [z0_face]}],
                loads=[{"kind": "force", "entities": [z100_face], "direction": top_face, "componentsN": [0, 0, -100]}],
            )
            run2 = s.c.tool("sw_simulation_run", document=d, studyName="横向弯曲", elementSizeMm=3.5)
            s.check("横向弯曲网格与求解", run2["meshed"] and run2["solved"] and run2["mesh"]["elementCount"] > 200, run2)

            res2 = s.c.tool(
                "sw_simulation_results",
                document=d,
                studyName="横向弯曲",
                displacementComponent="uy",
                reactionEntities=[z0_face],
            )
            rf2 = res2["reactionForces"]["selectedTotal"]
            s.check("横向弯曲支反力 |Fy| ≈ 100 N", abs(abs(rf2["fyN"]) - 100.0) < 2.0, rf2)

            tip_uy = max(abs(res2["displacementMm"]["min"]), abs(res2["displacementMm"]["max"]))
            expected_uy = 0.10526316
            uy_rel_err = abs(tip_uy - expected_uy) / expected_uy
            s.check("横向弯曲挠度对比解析解 (<6%)", uy_rel_err < 0.06, {"actual": tip_uy, "expected": expected_uy, "relErr": uy_rel_err})
            s.check("弯曲等效应力合理 (>=28 MPa)", res2["stressMpa"]["available"] and res2["stressMpa"]["max"] >= 28.0, res2["stressMpa"])

            # 4. 模态频率 Case 3：自定义各向同性材料
            # 一阶悬臂梁固有频率：1.8751^2 / (2*pi*L^2) * sqrt(EI / (rho*A)) ≈ 829.0 Hz
            s.c.tool(
                "sw_simulation_setup",
                document=d,
                studyName="模态频率",
                action="create",
                analysisType="frequency",
                modeCount=3,
                material={
                    "custom": True,
                    "name": "TestSteel",
                    "youngsModulusMpa": 200000,
                    "poissonsRatio": 0.3,
                    "densityKgM3": 7850,
                },
                restraints=[{"kind": "fixed", "entities": [z0_face]}],
            )
            run3 = s.c.tool("sw_simulation_run", document=d, studyName="模态频率", elementSizeMm=4.0)
            s.check("模态算例网格与求解", run3["meshed"] and run3["solved"], run3)

            res3 = s.c.tool("sw_simulation_results", document=d, studyName="模态频率")
            freq1 = res3["resonantFrequencies"]["modes"][0]["frequencyHz"]
            freq_rel_err = abs(freq1 - 829.0) / 829.0
            s.check("一阶模态频率对比解析解 (<5%)", res3["resonantFrequencies"]["modeCount"] == 3 and freq_rel_err < 0.05, {"actualHz": freq1, "expectedHz": 829.0, "relErr": freq_rel_err, "modes": res3["resonantFrequencies"]["modes"]})

            # 5. 稳态热传导 Case 4 + 算例激活/删除 + 异常拦截
            # 一维稳态导热热通量：q = k * dT / L = 16 * (100 - 20) / 0.1 = 12800 W/m^2
            s.c.tool(
                "sw_simulation_setup",
                document=d,
                studyName="稳态导热",
                action="create",
                analysisType="thermal",
                steadyState=True,
                material={"name": "AISI 304"},
                loads=[
                    {"kind": "temperature", "entities": [z0_face], "celsius": 100.0},
                    {"kind": "temperature", "entities": [z100_face], "celsius": 20.0},
                ],
            )
            run4 = s.c.tool("sw_simulation_run", document=d, studyName="稳态导热", elementSizeMm=5.0)
            s.check("稳态热算例网格与求解", run4["meshed"] and run4["solved"], run4)

            res4 = s.c.tool("sw_simulation_results", document=d, studyName="稳态导热")
            temp = res4["thermal"]["temperatureCelsius"]
            flux = res4["thermal"]["heatFluxWM2"]
            flux_rel_err = abs(flux["max"] - 12800.0) / 12800.0
            s.check("稳态温度边界精度 (<0.1°C)", abs(temp["min"] - 20.0) < 0.1 and abs(temp["max"] - 100.0) < 0.1, temp)
            s.check("稳态热通量对比解析解 (<2%)", flux_rel_err < 0.02, {"actual": flux["max"], "expected": 12800.0, "relErr": flux_rel_err})

            act_res = s.c.tool("sw_simulation_setup", document=d, studyName="轴向拉伸", action="activate")
            s.check("切换激活算例", act_res["study"]["name"] == "轴向拉伸" and act_res["study"]["active"] is True, act_res)
            s.near("读回网格尺寸 mm", act_res["study"]["mesh"]["elementSizeMm"], 4.0, 1e-4)

            del_res = s.c.tool("sw_simulation_setup", document=d, studyName="稳态导热", action="delete")
            s.check("删除算例后计数减一", del_res["studyCount"] == 3, del_res)

            # 错误输入拦截检查
            s.c.tool("sw_simulation_results", document=d, studyName="不存在的算例", expect_error=True)
            drw = s.new("drawing")
            s.c.tool("sw_simulation", document=drw, expect_error=True)
            s.close(drw)
            s.active(d)
            s.check("错误算例与工程图拦截完成", True)
    finally:
        if launched_pid:
            deadline = time.monotonic() + 3.0
            while time.monotonic() < deadline and _process_alive(launched_pid):
                time.sleep(0.25)
            if _process_alive(launched_pid):
                subprocess.run(["taskkill", "/PID", str(launched_pid), "/F"], capture_output=True)


if __name__ == "__main__":
    main()
