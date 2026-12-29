using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SolidworksMcp;
using SolidworksMcp.Cli;

static class Batch6P3Tests
{
    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Batch6P3Tests FAILED: " + name);
        Console.WriteLine($"PASS {name}");
    }

    public static void Run()
    {
        TestCliHelpSubcommands();
        TestCliSkillManagerUninstallSourceAndAntigravityDedupe();
        TestDrawingBalloonFitScaling();
        TestToolboxSafeHandleAndHkcuFallback();
        TestSustainabilitySplashMatcher();
        TestDaemonCaptureTempDirFollowsSwTempDir();
    }

    // 1. sw help schema|search|call|mcp|daemon|batch|doctor|skill exit code 0 and valid help output
    static void TestCliHelpSubcommands()
    {
        var originalOut = Console.Out;
        var cases = new (string Cmd, string ExpectedSnippet)[]
        {
            ("schema", "sw schema"),
            ("search", "sw search"),
            ("call", "sw call"),
            ("mcp", "sw mcp"),
            ("daemon", "sw daemon"),
            ("batch", "sw batch"),
            ("doctor", "sw doctor"),
            ("skill", "sw skill"),
        };

        foreach (var (cmd, expected) in cases)
        {
            using var sw = new StringWriter();
            int exitCode;
            try
            {
                Console.SetOut(sw);
                exitCode = CliHelp.HandleHelpCommand([cmd]);
            }
            finally
            {
                Console.SetOut(originalOut);
            }
            string output = sw.ToString();
            Check(exitCode == CliExitCodes.Ok && output.Contains(expected, StringComparison.OrdinalIgnoreCase),
                $"sw help {cmd} exits with 0 and prints help containing '{expected}'");
        }

        // Unknown topic still returns ArgumentError (2)
        using (var swErr = new StringWriter())
        {
            int badCode;
            try
            {
                Console.SetOut(swErr);
                badCode = CliHelp.HandleHelpCommand(["nonexistent_subcommand_xyz"]);
            }
            finally
            {
                Console.SetOut(originalOut);
            }
            Check(badCode == CliExitCodes.ArgumentError && swErr.ToString().Contains("unknown_command", StringComparison.Ordinal),
                "sw help <unknown> returns ArgumentError (2)");
        }
    }

    // 2. CliSkillManager: reject uninstall --source + dedupe antigravityDuplicate safely
    static void TestCliSkillManagerUninstallSourceAndAntigravityDedupe()
    {
        // 2a. uninstall --source MUST fail explicitly rather than being silently ignored
        foreach (var badArgs in new string[][]
        {
            ["uninstall", "--source", @"C:\temp\skill"],
            ["uninstall", "--source=C:\\temp\\skill"],
            ["uninstall", "--target", "codex", "--source", @"C:\temp\skill"]
        })
        {
            bool rejected = false;
            try
            {
                CliSkillManager.ParseCommandArgs(badArgs);
            }
            catch (CliArgumentException ex)
            {
                rejected = ex.Message.Contains("--source", StringComparison.Ordinal)
                    && ex.Message.Contains("uninstall", StringComparison.OrdinalIgnoreCase);
            }
            Check(rejected, $"CliSkillManager rejects '{string.Join(' ', badArgs)}' instead of silently ignoring --source");
        }

        var validUninstall = CliSkillManager.ParseCommandArgs(["uninstall", "--target", "codex", "--pretty"]);
        Check(validUninstall.SubCommand == "uninstall" && validUninstall.TargetSpec == "codex" && validUninstall.Pretty && validUninstall.SourceOverride == null,
            "CliSkillManager accepts valid uninstall --target --pretty");

        var validInstall = CliSkillManager.ParseCommandArgs(["install", "--source", @"C:\src"]);
        Check(validInstall.SubCommand == "install" && validInstall.SourceOverride == @"C:\src",
            "CliSkillManager continues accepting install --source");

        // 2b. dedupe cleans redundant managed loose Antigravity copy while protecting plugin and modified copies
        var tempRoot = Path.Combine(Path.GetTempPath(), "sw-p3-skill-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var srcDir = Path.Combine(tempRoot, "src");
            var fakeHome = Path.Combine(tempRoot, "home");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "SKILL.md"), "---\nname: solidworks\nmetadata:\n  version: \"1.1.1\"\n---\n# body\n");

            var pluginDir = Path.Combine(fakeHome, ".gemini", "config", "plugins", "solidworks", "skills", "solidworks");
            var looseDir = Path.Combine(fakeHome, ".gemini", "config", "skills", "solidworks");
            CliSkillManager.MirrorSkillDirectory(srcDir, pluginDir);

            // Install identical managed loose copy alongside plugin -> antigravityDuplicate=true
            Check(CliSkillManager.SyncDirectory(srcDir, looseDir) == "installed",
                "CliSkillManager installs managed loose Antigravity copy for duplicate test");
            Check(CliSkillManager.BuildStatusJson(fakeHome, srcDir)["antigravityDuplicate"]!.GetValue<bool>(),
                "BuildStatusJson detects antigravityDuplicate when plugin and managed loose copy coexist");

            // dedupe removes managed identical loose copy and keeps plugin intact
            var dedupeRes = CliSkillManager.DeduplicateAll(fakeHome);
            Check(dedupeRes.Action == "removed"
                && dedupeRes.AntigravityAction == "removed"
                && dedupeRes.CodexAction == "no_duplicate"
                && !Directory.Exists(looseDir)
                && Directory.Exists(pluginDir)
                && !CliSkillManager.BuildStatusJson(fakeHome, srcDir)["antigravityDuplicate"]!.GetValue<bool>(),
                "CliSkillManager dedupe removes identical managed loose Antigravity copy while preserving plugin copy");

            // Repeat dedupe is idempotent and never touches plugin
            var dedupeAgain = CliSkillManager.DeduplicateAll(fakeHome);
            Check(dedupeAgain.Action == "no_duplicate" && Directory.Exists(pluginDir),
                "CliSkillManager dedupe is idempotent and never deletes plugin copy");

            // Modified managed loose copy MUST be protected
            Check(CliSkillManager.SyncDirectory(srcDir, looseDir) == "installed",
                "Re-install managed loose copy for modified-protection test");
            File.AppendAllText(Path.Combine(looseDir, "SKILL.md"), "\n# local user edit\n");
            var dedupeModified = CliSkillManager.DeduplicateAll(fakeHome);
            Check(dedupeModified.Action == "protected"
                && dedupeModified.AntigravityAction == "protected"
                && Directory.Exists(looseDir)
                && Directory.Exists(pluginDir),
                "CliSkillManager dedupe protects locally modified Antigravity loose copy");

            // Clean up modified loose copy and test external (no receipt) loose copy protection
            Directory.Delete(looseDir, recursive: true);
            CliSkillManager.MirrorSkillDirectory(srcDir, looseDir);
            var dedupeExternal = CliSkillManager.DeduplicateAll(fakeHome);
            Check(dedupeExternal.Action == "protected"
                && dedupeExternal.AntigravityAction == "protected"
                && Directory.Exists(looseDir)
                && Directory.Exists(pluginDir),
                "CliSkillManager dedupe protects external (unmanaged) Antigravity loose copy");

            // Managed loose copy with different version/content from plugin returns "different" and is preserved
            Directory.Delete(looseDir, recursive: true);
            var otherSrc = Path.Combine(tempRoot, "src-v2");
            Directory.CreateDirectory(otherSrc);
            File.WriteAllText(Path.Combine(otherSrc, "SKILL.md"), "---\nname: solidworks\nmetadata:\n  version: \"2.0.0\"\n---\n# different\n");
            Check(CliSkillManager.SyncDirectory(otherSrc, looseDir) == "installed",
                "Install managed loose copy with different content from plugin");
            var dedupeDiff = CliSkillManager.DeduplicateAll(fakeHome);
            Check(dedupeDiff.Action == "different"
                && dedupeDiff.AntigravityAction == "different"
                && Directory.Exists(looseDir)
                && Directory.Exists(pluginDir),
                "CliSkillManager dedupe preserves managed loose copy whose content differs from plugin");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // 3. Drawing.MarkDimensions balloon fit logic supports 1..3+ digits without overflow
    static void TestDrawingBalloonFitScaling()
    {
        var b1 = DrawingLogic.FormatInspectionBalloon(1);
        var b99 = DrawingLogic.FormatInspectionBalloon(99);
        var b100 = DrawingLogic.FormatInspectionBalloon(100);
        var b999 = DrawingLogic.FormatInspectionBalloon(999);
        var b1000 = DrawingLogic.FormatInspectionBalloon(1000);
        var b99999 = DrawingLogic.FormatInspectionBalloon(99999);
        var b100000 = DrawingLogic.FormatInspectionBalloon(100000);

        Check(b1 == ("1", DrawingLogic.SwBalloonFit2Chars)
            && b99 == ("99", DrawingLogic.SwBalloonFit2Chars),
            "DrawingLogic keeps 2-char balloon fit for 1..99");
        Check(b100 == ("100", DrawingLogic.SwBalloonFit3Chars)
            && b999 == ("999", DrawingLogic.SwBalloonFit3Chars),
            "DrawingLogic widens to 3-char balloon fit for 100..999 (fixes 3-digit overflow)");
        Check(b1000 == ("1000", DrawingLogic.SwBalloonFit4Chars)
            && b99999 == ("99999", DrawingLogic.SwBalloonFit5Chars)
            && b100000 == ("100000", DrawingLogic.SwBalloonFitTightest),
            "DrawingLogic scales balloon fit cleanly for 4, 5, and 6+ digit numbers");

        bool rejectedZero = false;
        try { DrawingLogic.FormatInspectionBalloon(0); }
        catch (ArgumentOutOfRangeException) { rejectedZero = true; }
        Check(rejectedZero, "DrawingLogic rejects non-positive balloon item number");
    }

    // 4. ToolboxTables SafeHandle lifecycle + ToolboxRules HKCU fallback selection
    static void TestToolboxSafeHandleAndHkcuFallback()
    {
        Check(typeof(SafeHandleZeroOrMinusOneIsInvalid).IsAssignableFrom(typeof(ToolboxTables.SafeSqliteHandle)),
            "ToolboxTables.SafeSqliteHandle derives from SafeHandleZeroOrMinusOneIsInvalid");

        // HKCU fallback selection when default HKLM path does not contain database
        string hklmMissing = @"C:\MissingDefault\SOLIDWORKS Data";
        string hkcuCustom = @"D:\CustomUser\SOLIDWORKS Data";
        string selected = ToolboxRules.SelectToolboxRoot(
            [hklmMissing, hkcuCustom],
            dbPath => string.Equals(dbPath, ToolboxRules.DatabasePath(hkcuCustom), StringComparison.OrdinalIgnoreCase));
        Check(string.Equals(selected, Path.GetFullPath(hkcuCustom), StringComparison.OrdinalIgnoreCase),
            "ToolboxRules.SelectToolboxRoot falls back to HKCU custom path when HKLM default misses database");

        string directDbFile = Path.Combine(hkcuCustom, "lang", "english", "swbrowser.sldedb");
        string selectedFromDb = ToolboxRules.SelectToolboxRoot(
            [null, "", directDbFile],
            dbPath => string.Equals(dbPath, ToolboxRules.DatabasePath(hkcuCustom), StringComparison.OrdinalIgnoreCase));
        Check(string.Equals(selectedFromDb, Path.GetFullPath(hkcuCustom), StringComparison.OrdinalIgnoreCase),
            "ToolboxRules.SelectToolboxRoot derives root directory when registry points to swbrowser.sldedb");

        if (!OperatingSystem.IsWindows())
            return;

        var tempRoot = Path.Combine(Path.GetTempPath(), "sw-p3-sqlite-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            string db1 = Path.Combine(tempRoot, "test1.sldedb");
            CreateMinimalSqliteDb(db1);

            ToolboxTables.SafeSqliteHandle handleRef;
            using (var tables = new ToolboxTables(db1))
            {
                handleRef = tables.Handle;
                Check(!handleRef.IsInvalid && !handleRef.IsClosed,
                    "ToolboxTables opens SQLite database with valid open SafeSqliteHandle");
                var rows = tables.Read("Items");
                Check(rows.Length == 1 && rows[0].Field("Name") == "M6_Bolt",
                    "ToolboxTables reads enabled rows through SafeSqliteHandle");
            }
            Check(handleRef.IsClosed, "ToolboxTables.Dispose closes SafeSqliteHandle cleanly");

            // File handle must be released immediately after Dispose
            File.Delete(db1);
            Check(!File.Exists(db1), "Disposing ToolboxTables releases native SQLite file lock immediately");

            // Verify ObjectDisposedException after Dispose & idempotent second Dispose
            string db2 = Path.Combine(tempRoot, "test2.sldedb");
            CreateMinimalSqliteDb(db2);
            var disposedTables = new ToolboxTables(db2);
            disposedTables.Dispose();
            disposedTables.Dispose();
            bool threwDisposed = false;
            try { disposedTables.Read("Items"); }
            catch (ObjectDisposedException) { threwDisposed = true; }
            Check(threwDisposed, "ToolboxTables throws ObjectDisposedException after Dispose and tolerates double Dispose");
            File.Delete(db2);

            // Finalizer path: abandoned ToolboxTables without Dispose must still close via SafeHandle finalizer on GC
            string db3 = Path.Combine(tempRoot, "test3.sldedb");
            CreateMinimalSqliteDb(db3);
            var weakHandle = OpenAndAbandonToolboxTables(db3);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Check(!weakHandle.TryGetTarget(out _), "Abandoned ToolboxTables is collectible");
            File.Delete(db3);
            Check(!File.Exists(db3), "SafeSqliteHandle finalizer releases native SQLite handle on GC without explicit Dispose");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference<ToolboxTables> OpenAndAbandonToolboxTables(string dbPath)
    {
        var tables = new ToolboxTables(dbPath);
        _ = tables.Read("Items");
        return new WeakReference<ToolboxTables>(tables);
    }

    [DllImport("winsqlite3.dll")] static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out nint db, int flags, nint vfs);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint cb, nint arg, out nint errmsg);
    [DllImport("winsqlite3.dll")] static extern void sqlite3_free(nint ptr);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_close_v2(nint db);

    static void CreateMinimalSqliteDb(string path)
    {
        const int SQLITE_OPEN_READWRITE = 2;
        const int SQLITE_OPEN_CREATE = 4;
        int rc = sqlite3_open_v2(path, out nint db, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, 0);
        if (rc != 0 || db == 0) throw new InvalidOperationException($"Failed to create temp sqlite db (rc={rc}).");
        try
        {
            const string sql = "CREATE TABLE Items (Name TEXT, enabled TEXT); INSERT INTO Items VALUES ('M6_Bolt', '1'), ('Disabled_Bolt', '0');";
            rc = sqlite3_exec(db, sql, 0, 0, out nint err);
            if (err != 0) sqlite3_free(err);
            if (rc != 0) throw new InvalidOperationException($"Failed to populate temp sqlite db (rc={rc}).");
        }
        finally
        {
            sqlite3_close_v2(db);
        }
    }

    // 5. Sustainability splash matcher rejects standard error/warning/confirmation dialogs
    static void TestSustainabilitySplashMatcher()
    {
        // Reject English error MessageBox with identical Sustainability title
        Check(!SustainabilitySplashMatcher.IsSplashDialog(
            "#32770",
            "SOLIDWORKS Sustainability",
            [
                new DialogChildControl("Static", "Error: Failed to initialize GaBi LCA database."),
                new DialogChildControl("Button", "OK")
            ]),
            "SustainabilitySplashMatcher rejects English error #32770 dialog");

        // Reject Chinese error/license MessageBox with identical Sustainability title
        Check(!SustainabilitySplashMatcher.IsSplashDialog(
            "#32770",
            "SOLIDWORKS Sustainability",
            [
                new DialogChildControl("Static", "无法获取 SOLIDWORKS Sustainability 许可证，请检查配置。"),
                new DialogChildControl("Button", "确定")
            ]),
            "SustainabilitySplashMatcher rejects Chinese license error #32770 dialog");

        // Reject arbitrary unknown text + single OK button (never blindly click unknown prompts)
        Check(!SustainabilitySplashMatcher.IsSplashDialog(
            "#32770",
            "SOLIDWORKS Sustainability",
            [
                new DialogChildControl("Static", "GaBi service returned code 0x80040154."),
                new DialogChildControl("Button", "确定")
            ]),
            "SustainabilitySplashMatcher rejects unknown non-splash message with single OK button");

        // Reject Yes/No or OK/Cancel multi-button prompts even with welcome text
        Check(!SustainabilitySplashMatcher.IsSplashDialog(
            "#32770",
            "SOLIDWORKS Sustainability",
            [
                new DialogChildControl("Static", "Welcome to SOLIDWORKS Sustainability"),
                new DialogChildControl("Button", "是(&Y)"),
                new DialogChildControl("Button", "否(&N)")
            ]),
            "SustainabilitySplashMatcher rejects multi-button Yes/No confirmation dialog");

        // Reject non-#32770 window class or unrelated title
        Check(!SustainabilitySplashMatcher.IsSplashDialog("AfxFrameOrView140u", "SOLIDWORKS Sustainability", [])
            && !SustainabilitySplashMatcher.IsSplashDialog("#32770", "SOLIDWORKS", [new DialogChildControl("Static", "Welcome")]),
            "SustainabilitySplashMatcher rejects wrong window class or non-Sustainability title");

        // Accept genuine buttonless splash image dialog
        Check(SustainabilitySplashMatcher.IsSplashDialog(
            "#32770",
            "SOLIDWORKS Sustainability",
            [
                new DialogChildControl("Static", "")
            ]),
            "SustainabilitySplashMatcher accepts buttonless Sustainability splash screen");

        // Accept genuine Sustainability welcome/don't-show-again splash dialog
        Check(SustainabilitySplashMatcher.IsSplashDialog(
            "#32770",
            "SOLIDWORKS Sustainability",
            [
                new DialogChildControl("Static", "Welcome to SOLIDWORKS SustainabilityXpress"),
                new DialogChildControl("Button", "Don't show this again"),
                new DialogChildControl("Button", "&OK")
            ]),
            "SustainabilitySplashMatcher accepts welcome Sustainability splash with Don't show checkbox");
    }

    // 6. SwDaemonServer temp capture BMP directory respects SW_TEMP_DIR and falls back to Path.GetTempPath()
    static void TestDaemonCaptureTempDirFollowsSwTempDir()
    {
        const string envKey = "SW_TEMP_DIR";
        string? prev = Environment.GetEnvironmentVariable(envKey);
        var tempRoot = Path.Combine(Path.GetTempPath(), "sw-p3-captemp-" + Guid.NewGuid().ToString("N")[..8]);
        var customTempDir = Path.Combine(tempRoot, "nested-temp");
        try
        {
            Environment.SetEnvironmentVariable(envKey, customTempDir);
            Check(!Directory.Exists(customTempDir), "Custom SW_TEMP_DIR does not exist before capture");

            string resolvedDir = SwDaemonServer.ResolveCaptureTempDirPath();
            Check(string.Equals(resolvedDir, Path.GetFullPath(customTempDir), StringComparison.OrdinalIgnoreCase),
                "SwDaemonServer.ResolveCaptureTempDirPath honors SW_TEMP_DIR");

            string bmpPath = SwDaemonServer.CreateCaptureTempBmpPath();
            Check(Directory.Exists(customTempDir)
                && string.Equals(Path.GetDirectoryName(bmpPath), Path.GetFullPath(customTempDir), StringComparison.OrdinalIgnoreCase)
                && Path.GetExtension(bmpPath).Equals(".bmp", StringComparison.OrdinalIgnoreCase),
                "SwDaemonServer.CreateCaptureTempBmpPath creates SW_TEMP_DIR and places .bmp inside it");

            Environment.SetEnvironmentVariable(envKey, null);
            string fallbackDir = SwDaemonServer.ResolveCaptureTempDirPath();
            Check(string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(fallbackDir)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                    StringComparison.OrdinalIgnoreCase),
                "SwDaemonServer.ResolveCaptureTempDirPath falls back to Path.GetTempPath() when SW_TEMP_DIR is unset");

            string explicitFallback = SwDaemonServer.ResolveCaptureTempDirPath(tempDirEnv: "   ", systemTempPath: tempRoot);
            Check(string.Equals(explicitFallback, tempRoot, StringComparison.OrdinalIgnoreCase),
                "SwDaemonServer.ResolveCaptureTempDirPath ignores whitespace SW_TEMP_DIR and uses fallback");
        }
        finally
        {
            Environment.SetEnvironmentVariable(envKey, prev);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
