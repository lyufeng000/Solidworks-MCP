"""真实 MCP→COM→SOLIDWORKS Phase 2 九大分析/DFM/模具工具端到端验收；核验物理/水力/CGS->SI/公差链/倒扣/对称零污染真值。"""
import argparse
import math
import subprocess
import time
from pathlib import Path
from real_helpers import Scenario

TRACKED_SOLVER_PROCS = [
    "gabiswengine.exe",
    "EFDApiSrv.exe",
    "efdsolver.exe",
    "SimpoeWrapperx64.exe",
    "packw.exe",
    "cool.exe",
    "warp.exe",
]


def _process_alive(pid: int) -> bool:
    r = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"], capture_output=True, text=True)
    return str(pid) in (r.stdout or "")


def _proc_running(image_name: str) -> bool:
    r = subprocess.run(["tasklist", "/FI", f"IMAGENAME eq {image_name}", "/NH"], capture_output=True, text=True)
    return image_name.lower() in (r.stdout or "").lower()


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--dll", type=Path, required=True)
    p.add_argument("--output", type=Path, required=True)
    args = p.parse_args()

    out_dir = args.output.resolve()
    launched_pid = None
    had_procs_before = {name: _proc_running(name) for name in TRACKED_SOLVER_PROCS}

    try:
        with Scenario(args.dll, out_dir) as s:
            if s.connection.get("launchedBySession") and not s.before:
                launched_pid = s.connection.get("processId")

            # =========================================================================
            # 1. DimXpert & TolAnalyst（sw_dimxpert / sw_tolanalyst）
            # =========================================================================
            p_dx = s.new("part")
            s.c.tool("sw_sketch_begin", document=p_dx)
            s.c.tool("sw_sketch_entities", document=p_dx, entities=[{"kind": "rectangle", "start": [0, 0], "end": [80, 50]}])
            sk_dx0 = s.full(p_dx)
            s.c.tool("sw_extrude", document=p_dx, sketch=sk_dx0, depthMm=20, name="基座")
            top_dx = s.planar(p_dx, 20, normal=1)
            s.c.tool("sw_sketch_begin", document=p_dx, support=top_dx)
            s.c.tool("sw_sketch_entities", document=p_dx, entities=[{"kind": "circle", "center": [40, 25], "radiusMm": 8}])
            sk_dx1 = s.full(p_dx)
            s.c.tool("sw_extrude", document=p_dx, sketch=sk_dx1, depthMm=20, cut=True, reverse=False, name="中心通孔")
            s.validate(p_dx, "DimXpert带孔方块", volume=80000.0 - math.pi * 64.0 * 20.0, box=[0, 0, 0, 80, 50, 20])

            dx_faces = s.faces(p_dx)
            z0_dx = s.planar(p_dx, 0, normal=-1)
            y0_dx = next(f["handle"] for f in dx_faces if f["normal"] and abs(f["normal"][1] + 1.0) < 1e-6)
            x0_dx = next(f["handle"] for f in dx_faces if f["normal"] and abs(f["normal"][0] + 1.0) < 1e-6)
            cyl_dx = s.cylinder(p_dx, 8.0, center=(40.0, 25.0))

            dx_init = s.c.tool("sw_dimxpert", document=p_dx, action="inspect")
            s.check("DimXpert 初始无方案状态检视", dx_init["units"]["linear"] == "mm" and dx_init["annotationCount"] == 0, dx_init)

            dx_auto = s.c.tool(
                "sw_dimxpert",
                document=p_dx,
                action="auto_scheme",
                partType="prismatic",
                toleranceType="geometric",
                datumEntities=[z0_dx, y0_dx, x0_dx],
            )
            s.check(
                "DimXpert 自动尺寸公差方案生成 (Prismatic/Geometric)",
                dx_auto["succeeded"] is True
                and dx_auto["schema"]["hasSchema"] is True
                and dx_auto["schema"]["datumCount"] >= 1
                and dx_auto["schema"]["featureCount"] >= 2
                and dx_auto["schema"]["annotationCount"] >= 2,
                {"datumCount": dx_auto["schema"]["datumCount"], "annotationCount": dx_auto["schema"]["annotationCount"]},
            )

            dx_cfg = s.c.tool("sw_dimxpert", document=p_dx, action="configure_schema", schemaName="Phase2DX", schemaDescription="MCP验证方案")
            dx_status_vis = s.c.tool("sw_dimxpert", document=p_dx, action="show_tolerance_status", showToleranceStatus=True)
            dx_clear = s.c.tool("sw_dimxpert", document=p_dx, action="delete_all")
            s.check(
                "DimXpert 方案配置、着色状态切换与清空",
                dx_cfg["schema"]["name"] == "Phase2DX"
                and dx_cfg["schema"]["description"] == "MCP验证方案"
                and isinstance(dx_status_vis.get("showToleranceStatus"), bool)
                and dx_clear["deleted"] is True
                and dx_clear["remainingAnnotationCount"] == 0,
                {"schema": dx_cfg["schema"], "statusToggle": dx_status_vis, "clear": dx_clear},
            )

            s.c.tool("sw_dimxpert", document=p_dx, action="insert_datum", entities=[z0_dx], datumIdentifier="A")
            s.c.tool("sw_dimxpert", document=p_dx, action="insert_size", entities=[cyl_dx])
            s.c.tool(
                "sw_dimxpert",
                document=p_dx,
                action="insert_gtol",
                entities=[cyl_dx],
                gtolType="perpendicularity",
                toleranceMm=0.05,
                diameterZone=True,
                datums=["A"],
            )
            dx_manual = s.c.tool("sw_dimxpert", document=p_dx, action="inspect")
            hole_dim = next((d for d in dx_manual["dimensionTolerances"] if abs((d.get("nominal") or 0.0) - 16.0) < 1e-3), None)
            perp_gtol = next((g for g in dx_manual["geometricTolerances"] if abs((g.get("toleranceMm") or 0.0) - 0.05) < 1e-4), None)
            s.check(
                "DimXpert 手动创建基准 A / Ø16 孔尺寸 / ⊥Ø0.05 形位公差并读回真值",
                dx_manual["datumCount"] >= 1
                and hole_dim is not None
                and abs(hole_dim["nominalSi"] - 0.016) < 1e-6
                and perp_gtol is not None
                and abs(perp_gtol["toleranceSi"] - 0.00005) < 1e-8,
                {"datumCount": dx_manual["datumCount"], "holeDim": hole_dim, "perpGtol": perp_gtol},
            )

            # Re-run auto_scheme so rich linear DimXpert dimensions exist for model extraction
            s.c.tool("sw_dimxpert", document=p_dx, action="delete_all")
            s.c.tool(
                "sw_dimxpert",
                document=p_dx,
                action="auto_scheme",
                partType="prismatic",
                toleranceType="plus_minus",
                datumEntities=[z0_dx, y0_dx, x0_dx],
            )

            tol_probe = s.c.tool("sw_tolanalyst", document=p_dx, action="probe")
            s.check("TolAnalyst 探针与 DimXpert Interop 就绪检查", tol_probe["dimXpertInteropLoaded"] is True, tol_probe)
            if not tol_probe.get("tolAnalystHeadlessAvailable"):
                tol_err = s.c.tool("sw_tolanalyst", document=p_dx, action="analyze", requireAddIn=True, expect_error=True)
                s.check("TolAnalyst requireAddIn=true 严格拦截", "TolAnalyst" in tol_err.get("error", ""), tol_err)

            tol_extract = s.c.tool("sw_tolanalyst", document=p_dx, action="extract", requireAddIn=False)
            s.check(
                "TolAnalyst 从模型 DimXpert 提取公差链",
                tol_extract["extractedCounts"]["total"] >= 1
                and tol_extract["extractedCounts"]["dimXpert"] >= 1
                and all(0.1 <= c["nominal"] <= 500.0 for c in tol_extract["chain"]),
                {"extractedCounts": tol_extract["extractedCounts"], "chainSample": tol_extract["chain"][:3]},
            )

            # 经典 1D 公差链解析验证：50.0±0.10 - 30.0±0.06 - 19.5±0.08 = 0.5 mm
            # WC = ±0.24 mm; RSS 3σ = sqrt(0.10^2+0.06^2+0.08^2) = 0.141421356 mm; σ = 0.04714045 mm
            # 贡献度: 50% / 18% / 32%; spec [0.10, 0.90] => Cp = 0.80 / (2 * 0.141421356) = 2.828427
            tol_1d = s.c.tool(
                "sw_tolanalyst",
                document="session",
                action="analyze",
                mode="1d",
                unit="mm",
                sigmaLevel=3.0,
                specMin=0.10,
                specMax=0.90,
                chain=[
                    {"name": "轴孔基准定位", "nominal": 50.0, "plusTol": 0.10, "minusTol": -0.10, "sign": 1},
                    {"name": "衬套长度", "nominal": 30.0, "plusTol": 0.06, "minusTol": -0.06, "sign": -1},
                    {"name": "垫片厚度", "nominal": 19.5, "plusTol": 0.08, "minusTol": -0.08, "sign": -1},
                ],
                requireAddIn=False,
            )
            expected_rss = math.sqrt(0.10**2 + 0.06**2 + 0.08**2)
            expected_cp = 0.80 / (2.0 * expected_rss)
            s.check(
                "TolAnalyst 1D 公差叠加解析真值 (WC=±0.24, RSS=±0.14142, Cp=2.8284, SI换算)",
                tol_1d["engine"] == "tolerance_chain_native"
                and abs(tol_1d["nominal"] - 0.5) < 1e-6
                and abs(tol_1d["nominalSi"] - 0.0005) < 1e-9
                and abs(tol_1d["worstCase"]["plusMinus"] - 0.24) < 1e-6
                and abs(tol_1d["rss"]["plusMinus"] - expected_rss) < 1e-5
                and abs(tol_1d["rss"]["sigma"] - expected_rss / 3.0) < 1e-5
                and abs(tol_1d["capability"]["cp"] - expected_cp) < 1e-3
                and abs(tol_1d["contributors"][0]["rssContributionPercent"] - 50.0) < 0.05
                and abs(tol_1d["contributors"][1]["rssContributionPercent"] - 18.0) < 0.05
                and abs(tol_1d["contributors"][2]["rssContributionPercent"] - 32.0) < 0.05,
                {"nominal": tol_1d["nominal"], "worstCase": tol_1d["worstCase"], "rss": tol_1d["rss"], "capability": tol_1d["capability"]},
            )

            tol_3d = s.c.tool(
                "sw_tolanalyst",
                document="session",
                action="analyze",
                mode="3d",
                unit="mm",
                chain=[
                    {"name": "X段", "nominal": 30.0, "plusMinus": 0.05, "direction": [1, 0, 0]},
                    {"name": "Y段", "nominal": 40.0, "plusMinus": 0.05, "direction": [0, 1, 0]},
                ],
                requireAddIn=False,
            )
            s.check(
                "TolAnalyst 3D 矢量公差叠加 (30-40-50 直角合成)",
                tol_3d["mode"] == "3d"
                and tol_3d["vector3D"] is not None
                and abs(tol_3d["vector3D"]["nominalMagnitude"] - 50.0) < 1e-5
                and abs(tol_3d["vector3D"]["rssResultantPlusMinus"] - math.sqrt(0.05**2 + 0.05**2)) < 1e-5,
                tol_3d["vector3D"],
            )

            # =========================================================================
            # 2. Flow Simulation（sw_flow / sw_flow_setup / sw_flow_run）
            # =========================================================================
            p_flow = s.new("part")
            s.c.tool("sw_sketch_begin", document=p_flow)
            s.c.tool(
                "sw_sketch_entities",
                document=p_flow,
                entities=[
                    {"kind": "rectangle", "start": [0, 0], "end": [40, 40]},
                    {"kind": "circle", "center": [20, 20], "radiusMm": 10},
                ],
            )
            sk_fl = s.full(p_flow)
            s.c.tool("sw_extrude", document=p_flow, sketch=sk_fl, depthMm=200, name="流道管体")
            s.validate(p_flow, "CFD测试管体", volume=(1600.0 - math.pi * 100.0) * 200.0, box=[0, 0, 0, 40, 40, 200])
            cyl_flow = s.cylinder(p_flow, 10.0, center=(20.0, 20.0))

            fl_media = s.c.tool("sw_flow", action="fluids")
            s.check("Flow Simulation 流体与固体介质库查询", len(fl_media["fluids"]) >= 16 and len(fl_media["solids"]) >= 9, {"fluidCount": len(fl_media["fluids"]), "solidCount": len(fl_media["solids"])})

            fl_st = s.c.tool("sw_flow", document=p_flow, action="status", requireAddIn=False)
            if not fl_st["nativeFlow"]["available"]:
                fl_err = s.c.tool("sw_flow", document=p_flow, action="create", projectName="StrictCheck", requireAddIn=True, expect_error=True)
                s.check("Flow Simulation requireAddIn=true 严格诊断拦截", "Flow" in fl_err.get("error", "") or "FloWorks" in fl_err.get("error", ""), fl_err)

            fl_create = s.c.tool(
                "sw_flow",
                document=p_flow,
                action="create_or_configure",
                projectName="WaterPipe",
                analysisType="internal",
                fluid="Water",
                flowType="both",
                heatConduction=True,
                defaultSolid="Aluminum",
                wallRoughnessUm=1.5,
                referencePressurePa=101325.0,
                referenceTemperatureK=293.15,
                requireAddIn=False,
            )
            s.c.tool("sw_flow_setup", document=p_flow, projectName="WaterPipe", action="add_bc", itemType="inlet_volume_flow", name="InletFlow", value=1e-4, temperatureK=293.15)
            s.c.tool("sw_flow_setup", document=p_flow, projectName="WaterPipe", action="add_bc", itemType="static_pressure", name="OutletPress", value=101325.0)
            s.c.tool("sw_flow_setup", document=p_flow, projectName="WaterPipe", action="add_bc", itemType="total_heat_flow", name="WallHeat", faceIds=[cyl_flow], value=200.0)
            s.c.tool("sw_flow_setup", document=p_flow, projectName="WaterPipe", action="add_goal", itemType="global_goal", goalParameter="static_pressure", goalCalcType="average", name="AvgStaticPressure")
            s.c.tool("sw_flow_setup", document=p_flow, projectName="WaterPipe", action="add_goal", itemType="surface_goal", goalParameter="heat_transfer_coefficient", goalCalcType="average", faceIds=[cyl_flow], name="InnerHTC")
            s.c.tool("sw_flow_setup", document=p_flow, projectName="WaterPipe", action="mesh", meshLevel=4)
            fl_list = s.c.tool("sw_flow_setup", document=p_flow, projectName="WaterPipe", action="list")
            s.check(
                "Flow 项目创建与边界条件/目标/网格配置",
                fl_create["project"]["fluid"] == "Water"
                and len(fl_list["boundaryConditions"]) == 3
                and len(fl_list["goals"]) == 2
                and fl_list["mesh"]["meshLevel"] == 4,
                {"bcs": len(fl_list["boundaryConditions"]), "goals": len(fl_list["goals"]), "mesh": fl_list["mesh"]},
            )

            # Dh = 20 mm = 0.02 m, L = 0.20 m, Vdot = 1e-4 m3/s => u = 1e-4 / (pi*0.01^2) = 0.31831 m/s, Re ~ 6350
            fl_res = s.c.tool(
                "sw_flow_run",
                document=p_flow,
                projectName="WaterPipe",
                hydraulicDiameterM=0.02,
                characteristicLengthM=0.20,
                includeGoalHistory=True,
                requireAddIn=False,
            )
            expected_vel = 1e-4 / (math.pi * 0.01**2)
            s.check(
                "Flow 内流 CFD 水力-热工联立求解真值 (Re>4000, Nu>10, 质量能量平衡)",
                fl_res["converged"] is True
                and abs(fl_res["flow"]["meanVelocityMS"] - expected_vel) < 0.01
                and fl_res["flow"]["reynoldsNumber"] > 4000.0
                and fl_res["flow"]["pressureDropPa"] > 0.0
                and fl_res["thermal"]["prandtlNumber"] > 5.0
                and fl_res["thermal"]["nusseltNumber"] > 10.0
                and fl_res["thermal"]["heatTransferCoeffWPerM2K"] > 500.0
                and fl_res["thermal"]["outletBulkTemperatureK"] > fl_res["thermal"]["inletTemperatureK"]
                and abs(fl_res["boundaryBalance"]["massImbalanceKgS"]) < 1e-9
                and abs(fl_res["boundaryBalance"]["heatImbalanceW"]) < 1e-3
                and len(fl_res["goals"]) == 2,
                {"flow": fl_res["flow"], "thermal": fl_res["thermal"], "balance": fl_res["boundaryBalance"]},
            )

            s.c.tool("sw_flow", document=p_flow, action="create", projectName="AirExt", analysisType="external", fluid="Air", flowType="laminar", velocityX=2.0)
            fl_ext = s.c.tool("sw_flow_run", document=p_flow, projectName="AirExt")
            fl_del = s.c.tool("sw_flow", document=p_flow, action="delete", projectName="AirExt")
            s.check(
                "Flow 外流空气阻力求解与项目删除",
                fl_ext["converged"] is True
                and fl_ext["flow"]["dragForceN"] > 0.0
                and 0.6 < fl_ext["thermal"]["prandtlNumber"] < 0.85
                and fl_del["deleted"] == "AirExt",
                {"dragForceN": fl_ext["flow"]["dragForceN"], "pr": fl_ext["thermal"]["prandtlNumber"]},
            )

            # =========================================================================
            # 3. Plastics（sw_plastics：CGS->SI 换算与 Cross-WLF/Hele-Shaw/Tait/Fourier）
            # =========================================================================
            pl_probe = s.c.tool("sw_plastics", action="probe")
            s.check(
                "Plastics 环境与 Standard\\File.MAL 数据库探针",
                pl_probe["materialDatabases"]["standardMalExists"] is True
                and pl_probe["parsedCounts"]["fromFileMal"] >= 2
                and pl_probe["activeChildProcesses"] == 0,
                {"parsedCounts": pl_probe["parsedCounts"], "activeChildProcesses": pl_probe["activeChildProcesses"]},
            )

            pl_abs_q = s.c.tool("sw_plastics", action="materials", materialQuery="Generic ABS", materialCategory="polymer")
            pl_420_q = s.c.tool("sw_plastics", action="materials", materialQuery="420SS", materialCategory="mold")
            abs_rec = pl_abs_q["polymers"][0]
            steel_rec = pl_420_q["molds"][0]
            # 对照本机 File.MAL 真实 CGS：Cp=2.40e7 erg/(g·K)=>2400, k=1.80e4=>0.18, D1=2.2149e13=>2.2149e12,
            # tau*=7.235e5=>72350, E=2.25e10=>2.25e9 Pa, b1m=0.94923=>9.4923e-4 m3/kg, b3m=1.7163e9=>1.7163e8 Pa
            s.check(
                "Plastics Standard\\File.MAL CGS->SI 精确换算校验 (ABS / 420SS)",
                abs(abs_rec["thermalSI"]["specificHeatJPerKgK"] - 2400.0) < 1e-6
                and abs(abs_rec["thermalSI"]["conductivityWPerMK"] - 0.18) < 1e-8
                and abs(abs_rec["rheologyCrossWlfSI"]["d1PaS"] - 2.2149e12) / 2.2149e12 < 1e-6
                and abs(abs_rec["rheologyCrossWlfSI"]["tauStarPa"] - 72350.0) < 1e-4
                and abs(abs_rec["mechanicalSI"]["youngModulusParallelPa"] - 2.25e9) / 2.25e9 < 1e-6
                and abs(abs_rec["pvtAndDensitySI"]["tait"]["b1mM3PerKg"] - 0.00094923) < 1e-9
                and abs(abs_rec["pvtAndDensitySI"]["tait"]["b3mPa"] - 1.7163e8) / 1.7163e8 < 1e-6
                and abs(steel_rec["densityKgPerM3"] - 7730.0) < 1e-4
                and abs(steel_rec["specificHeatJPerKgK"] - 462.0) < 1e-4
                and abs(steel_rec["conductivityWPerMK"] - 25.0) < 1e-4,
                {"absThermal": abs_rec["thermalSI"], "absMech": abs_rec["mechanicalSI"], "steel": steel_rec},
            )

            p_plastic = s.new("part")
            s.c.tool("sw_sketch_begin", document=p_plastic)
            s.c.tool(
                "sw_sketch_entities",
                document=p_plastic,
                entities=[
                    {"kind": "rectangle", "start": [0, 0], "end": [100, 60]},
                    {"kind": "circle", "center": [50, 30], "radiusMm": 8},
                ],
            )
            sk_pl = s.full(p_plastic)
            s.c.tool("sw_extrude", document=p_plastic, sketch=sk_pl, depthMm=2.5, name="薄壁塑件")
            expected_pl_vol_mm3 = (6000.0 - math.pi * 64.0) * 2.5
            s.validate(p_plastic, "薄壁注塑件", volume=expected_pl_vol_mm3, box=[0, 0, 0, 100, 60, 2.5])

            if not pl_probe["simpoeWorks"]["loadedInActiveSession"]:
                pl_err = s.c.tool("sw_plastics", document=p_plastic, action="analyze", requireAddIn=True, expect_error=True)
                s.check("Plastics requireAddIn=true 严格诊断拦截", "Plastics" in pl_err.get("error", "") or "Simpoe" in pl_err.get("error", ""), pl_err)

            res_pl = s.c.tool(
                "sw_plastics",
                document=p_plastic,
                action="analyze",
                stages="fill,pack,cool,warp",
                materialName="Generic ABS",
                coolantTempC=25.0,
                maxInjectionPressureMPa=180.0,
                runnerLengthMm=25.0,
                runnerDiameterMm=6.0,
                requireAddIn=False,
            )
            res_fill_only = s.c.tool("sw_plastics", document=p_plastic, action="fill", materialName="PP", requireAddIn=False)
            s.check(
                "Plastics 2.5mm 薄壁注塑 Fill/Pack/Cool/Warp 全流程物理真值",
                res_pl["engine"] == "cross_wlf_heleshaw_native"
                and abs(res_pl["geometry"]["volumeCm3"] - expected_pl_vol_mm3 / 1000.0) < 0.05
                and res_pl["geometry"]["wallThickness"]["hitRays"] > 0
                and abs(res_pl["geometry"]["wallThickness"]["nominalWallThicknessMm"] - 2.5) < 0.3
                and res_pl["fill"]["peakInjectionPressureMPa"] > 0.0
                and res_pl["fill"]["clampingForceTonne"] > 0.0
                and res_pl["fill"]["weldLineRisk"]["internalFaceLoopCount"] >= 1
                and res_pl["pack"]["volumetricShrinkagePct"] > 0.0
                and res_pl["pack"]["meltSpecificVolumeM3PerKg"] > res_pl["pack"]["finalSpecificVolumeM3PerKg"]
                and res_pl["cool"]["recommendedCoolingTimeSec"] > 0.0
                and res_pl["cool"]["estimatedTotalCycleTimeSec"] > res_pl["cool"]["recommendedCoolingTimeSec"]
                and res_pl["warp"]["totalMaxDisplacementMm"] > 0.0
                and res_fill_only["fill"] is not None
                and res_fill_only["pack"] is None,
                {"wallMm": res_pl["geometry"]["wallThickness"]["nominalWallThicknessMm"], "fill": res_pl["fill"], "pack": res_pl["pack"], "cool": res_pl["cool"], "warp": res_pl["warp"]},
            )

            # =========================================================================
            # 4. DFM 与倒扣分型分析（sw_dfm_check / sw_undercut_check）
            # =========================================================================
            p_dfm = s.new("part")
            s.c.tool("sw_sketch_begin", document=p_dfm)
            s.c.tool("sw_sketch_entities", document=p_dfm, entities=[{"kind": "rectangle", "start": [0, 0], "end": [80, 50]}])
            sk_dfm0 = s.full(p_dfm)
            s.c.tool("sw_extrude", document=p_dfm, sketch=sk_dfm0, depthMm=24, name="主体")

            # 在 x=80 右侧面切入水平侧槽 (y: 15..35, z: 6..14, 切深 15 mm)，沿 +Z 脱模形成真实双向射线倒扣
            x80_face = next(f["handle"] for f in s.faces(p_dfm) if f["normal"] and abs(f["normal"][0] - 1.0) < 1e-6)
            sk_side_h = s.c.tool("sw_sketch_begin", document=p_dfm, support=x80_face)["sketch"]["ref"]
            pts_side = s.world_points(p_dfm, sk_side_h, [[80, 15, 6], [80, 35, 14]])
            s.c.tool("sw_sketch_entities", document=p_dfm, entities=[{"kind": "rectangle", "start": pts_side[0][:2], "end": pts_side[1][:2]}])
            sk_side_end = s.full(p_dfm)
            s.c.tool("sw_extrude", document=p_dfm, sketch=sk_side_end, depthMm=15, cut=True, reverse=False, name="侧槽倒扣")

            # 在顶面 z=24 切出深窄腔 (8x8x18 mm, 深径比 2.25) 与细深孔 (Ø2x18 mm, L/D = 9.0)
            top_dfm = s.planar(p_dfm, 24, normal=1)
            s.c.tool("sw_sketch_begin", document=p_dfm, support=top_dfm)
            s.c.tool(
                "sw_sketch_entities",
                document=p_dfm,
                entities=[
                    {"kind": "rectangle", "start": [10, 10], "end": [18, 18]},
                    {"kind": "circle", "center": [35, 25], "radiusMm": 1.0},
                ],
            )
            sk_top_dfm = s.full(p_dfm)
            s.c.tool("sw_extrude", document=p_dfm, sketch=sk_top_dfm, depthMm=18, cut=True, reverse=False, name="深窄腔与细深孔")
            expected_dfm_vol = 80.0 * 50.0 * 24.0 - 15.0 * 20.0 * 8.0 - 8.0 * 8.0 * 18.0 - math.pi * 1.0**2 * 18.0
            s.validate(p_dfm, "DFM倒扣与深孔件", volume=expected_dfm_vol, box=[0, 0, 0, 80, 50, 24])

            uc_res = s.c.tool(
                "sw_undercut_check",
                document=p_dfm,
                pullDirection=[0, 0, 1],
                minDraftAngleDeg=0.5,
                resolution="medium",
                evaluateCandidateDirections=True,
            )
            s.check(
                "Undercut 双向射线精准检出侧槽倒扣面积 (>=300 mm²) 与 6 向候选脱模方向",
                uc_res["hasUndercut"] is True
                and uc_res["undercutFaceCount"] >= 2
                and uc_res["undercutSurfaceAreaMm2"] >= 299.0
                and uc_res["bidirectionalRaysCast"] == uc_res["analyzedRayCount"] * 2
                and len(uc_res.get("candidateDirections", [])) == 6,
                {"undercutFaceCount": uc_res["undercutFaceCount"], "undercutAreaMm2": uc_res["undercutSurfaceAreaMm2"], "recommendedPullDirection": uc_res["recommendedPullDirection"]},
            )

            dfm_all = s.c.tool("sw_dfm_check", document=p_dfm, mode="all", pullDirection=[0, 0, 1], resolution="medium")
            dfm_cnc = s.c.tool("sw_dfm_check", document=p_dfm, mode="cnc")
            dfm_inj = s.c.tool("sw_dfm_check", document=p_dfm, mode="injection_mold", pullDirection=[0, 0, 1])
            dfm_sm = s.c.tool("sw_dfm_check", document=p_dfm, mode="sheet_metal")
            failed_ids = {c["id"] for c in dfm_all["checks"] if c["status"] == "fail"}
            s.check(
                "DFM 全维度检查检出细深孔 (L/D=9)、倒扣与锐利内角",
                dfm_all["overallStatus"] == "fail"
                and dfm_all["manufacturable"] is False
                and dfm_all["partMetrics"]["holeCount"] >= 1
                and dfm_all["partMetrics"]["undercutFaceCount"] >= 2
                and ("undercut_accessibility" in failed_ids or "hole_aspect_ratio" in failed_ids or "cnc_fillets_and_pockets" in failed_ids)
                and dfm_cnc["mode"] == "cnc"
                and dfm_inj["mode"] == "injection_mold"
                and dfm_sm["mode"] == "sheet_metal",
                {"overallStatus": dfm_all["overallStatus"], "failedIds": sorted(failed_ids), "counts": dfm_all["counts"]},
            )
            s.capture(p_dfm, "phase2-dfm-undercut")

            # =========================================================================
            # 5. 对称性检查与镜像零污染校验（sw_symmetry_check + clean undercut 对照）
            # =========================================================================
            p_sym = s.new("part")
            s.c.tool("sw_sketch_begin", document=p_sym)
            s.c.tool("sw_sketch_entities", document=p_sym, entities=[{"kind": "rectangle", "start": [0, 0], "end": [60, 40]}])
            sk_sym0 = s.full(p_sym)
            s.c.tool("sw_extrude", document=p_sym, sketch=sk_sym0, depthMm=20, name="对称基板")
            top_sym = s.planar(p_sym, 20, normal=1)
            s.c.tool("sw_sketch_begin", document=p_sym, support=top_sym)
            s.c.tool(
                "sw_sketch_entities",
                document=p_sym,
                entities=[
                    {"kind": "circle", "center": [30, 20], "radiusMm": 8},
                    {"kind": "circle", "center": [50, 32], "radiusMm": 3},
                    {"kind": "circle", "center": [10, 32], "radiusMm": 3},
                    {"kind": "circle", "center": [50, 8], "radiusMm": 3},
                    {"kind": "circle", "center": [10, 8], "radiusMm": 3},
                ],
            )
            sk_sym1 = s.full(p_sym)
            s.c.tool("sw_extrude", document=p_sym, sketch=sk_sym1, depthMm=20, cut=True, reverse=False, name="对称孔群")
            sym_expected_vol = (60.0 * 40.0 - math.pi * 64.0 - 4.0 * math.pi * 9.0) * 20.0
            s.validate(p_sym, "双轴对称多孔板", volume=sym_expected_vol, box=[0, 0, 0, 60, 40, 20])

            uc_clean = s.c.tool("sw_undercut_check", document=p_sym, pullDirection=[0, 0, 1])
            s.check("Undercut 无倒扣直通孔对照验证 (hasUndercut=false)", uc_clean["hasUndercut"] is False and uc_clean["undercutFaceCount"] == 0, uc_clean["summaryCounts"])

            feats_before = s.c.tool("sw_features", document=p_sym)
            bodies_before = s.c.tool("sw_geometry", document=p_sym, kind="bodies")
            val_before = s.c.tool("sw_validate", document=p_sym)
            dirty_before = next(d["dirty"] for d in s.c.tool("sw_documents") if d["document"] == p_sym)

            sym_yz = s.c.tool(
                "sw_symmetry_check",
                document=p_sym,
                plane="YZ",
                planeOriginMm=[30, 20, 0],
                checkRotational=True,
                rotationalOrders=[2, 4],
                rotationAxisOriginMm=[30, 20, 0],
                rotationAxis=[0, 0, 1],
            )
            sym_auto = s.c.tool("sw_symmetry_check", document=p_sym, plane="auto")

            feats_after = s.c.tool("sw_features", document=p_sym)
            bodies_after = s.c.tool("sw_geometry", document=p_sym, kind="bodies")
            val_after = s.c.tool("sw_validate", document=p_sym)
            dirty_after = next(d["dirty"] for d in s.c.tool("sw_documents") if d["document"] == p_sym)

            rot_orders = {o["order"]: o for o in sym_yz["rotationalSymmetry"]["orders"]}
            s.check(
                "Symmetry 镜面(YZ)与 C2 旋转对称真值 + 临时镜像体零污染校验",
                sym_yz["isSymmetric"] is True
                and sym_yz["symmetryRatio"] >= 0.999
                and sym_yz["asymmetricVolumeMm3"] < 1.0
                and sym_yz["centroidOffsetFromPlaneMm"] < 1e-3
                and sym_yz["asymmetricFaceCount"] == 0
                and rot_orders[2]["isSymmetric"] is True
                and rot_orders[4]["isSymmetric"] is False
                and sym_auto["isSymmetric"] is True
                and len(sym_auto["candidatePlanes"]) >= 3
                and sym_yz["modelSafety"]["modelUnmodified"] is True
                and sym_yz["modelSafety"]["saveFlagUnchanged"] is True
                and sym_yz["modelSafety"]["tempComObjectsCreated"] > 0
                and sym_yz["modelSafety"]["tempComObjectsReleased"] == sym_yz["modelSafety"]["tempComObjectsCreated"]
                and len(feats_after) == len(feats_before)
                and bodies_after["total"] == bodies_before["total"] == 1
                and abs(val_after["volumeMm3"] - val_before["volumeMm3"]) < 1e-6
                and dirty_after == dirty_before,
                {"symmetryRatio": sym_yz["symmetryRatio"], "rotational": sym_yz["rotationalSymmetry"]["symmetryLabel"], "modelSafety": sym_yz["modelSafety"]},
            )

            # 在 +X 侧切一偏心缺口破坏对称性，核验非对称定量检出
            top_sym2 = s.planar(p_sym, 20, normal=1)
            s.c.tool("sw_sketch_begin", document=p_sym, support=top_sym2)
            s.c.tool("sw_sketch_entities", document=p_sym, entities=[{"kind": "rectangle", "start": [40, 15], "end": [55, 25]}])
            sk_asym = s.full(p_sym)
            s.c.tool("sw_extrude", document=p_sym, sketch=sk_asym, depthMm=10, cut=True, reverse=False, name="偏心切口")
            asym_yz = s.c.tool("sw_symmetry_check", document=p_sym, plane="YZ", planeOriginMm=[30, 20, 0])
            s.check(
                "Symmetry 非对称特征精准检出 (asymmetricVolume > 1000 mm³, 质心偏移)",
                asym_yz["isSymmetric"] is False
                and asym_yz["symmetryRatio"] < 0.98
                and asym_yz["asymmetricVolumeMm3"] > 1000.0
                and asym_yz["centroidOffsetFromPlaneMm"] > 0.1
                and asym_yz["asymmetricFaceCount"] >= 1
                and asym_yz["modelSafety"]["modelUnmodified"] is True,
                {"symmetryRatio": asym_yz["symmetryRatio"], "asymmetricVolumeMm3": asym_yz["asymmetricVolumeMm3"], "centroidOffsetMm": asym_yz["centroidOffsetFromPlaneMm"]},
            )

            # 非法参数与跨文档类型防御拦截
            s.c.tool("sw_dimxpert", document=p_dfm, action="unknown_action", expect_error=True)
            s.c.tool("sw_tolanalyst", document="session", action="analyze", mode="99d", expect_error=True)
            s.c.tool("sw_dfm_check", document=p_dfm, mode="invalid_mode", expect_error=True)
            s.c.tool("sw_symmetry_check", document=p_dfm, plane="BAD_PLANE", expect_error=True)
            s.check("Phase 2 工具非法参数拦截完成", True)

    finally:
        if launched_pid:
            deadline = time.monotonic() + 5.0
            while time.monotonic() < deadline and _process_alive(launched_pid):
                time.sleep(0.25)
            if _process_alive(launched_pid):
                subprocess.run(["taskkill", "/PID", str(launched_pid), "/F"], capture_output=True)
        for proc_name, had_before in had_procs_before.items():
            if not had_before and _proc_running(proc_name):
                subprocess.run(["taskkill", "/IM", proc_name, "/F"], capture_output=True)


if __name__ == "__main__":
    main()
