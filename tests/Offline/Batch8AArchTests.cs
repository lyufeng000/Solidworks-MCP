using System.Text.Json;
using SolidworksMcp;
using SolidworksMcp.Cli;

static class Batch8AArchTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception($"Batch8AArchTests FAIL: {message}");
        Console.WriteLine($"PASS Batch8A {message}");
    }

    internal static void Run()
    {
        TestKnownCommandWhitelist();
        TestEventsPolicyAndThrottling();
        TestDocumentManagerServiceOffline();
        TestToolRegistryDocMgrContract();
    }

    enum FakeSwCommandsEnum
    {
        swCommands_SimulationPro = 42801
    }

    static void TestKnownCommandWhitelist()
    {
        SwCommandWhitelist.ClearCacheForTests();
        var all = SwCommandWhitelist.AllKnownCommands;
        Check(all.Count == 4, $"SwKnownCommand whitelist contains only 4 Simulation editions (actual={all.Count})");

        // Verify every defined SwKnownCommand resolves with verified SW 2026 default IDs
        var expectedDefaults = new Dictionary<SwKnownCommand, int>
        {
            [SwKnownCommand.SimulationStd] = 3433,
            [SwKnownCommand.SimulationPro] = 3434,
            [SwKnownCommand.SimulationPremium] = 3435,
            [SwKnownCommand.SimulationDesigner] = 3527,
        };

        foreach (var (cmd, expectedId) in expectedDefaults)
        {
            Check(SwCommandWhitelist.TryResolveKnownCommandId(cmd, out int id) && id == expectedId,
                $"SwKnownCommand.{cmd} resolves to SW 2026 default {expectedId}");
        }

        // Dynamic swCommands_e enum type overrides default when present, falls back when absent
        Check(SwCommandWhitelist.TryResolveKnownCommandId(SwKnownCommand.SimulationPro, out int overriddenId, typeof(FakeSwCommandsEnum))
            && overriddenId == 42801,
            "SwCommandWhitelist resolves command ID dynamically from swCommands_e enum type");
        Check(SwCommandWhitelist.TryResolveKnownCommandId(SwKnownCommand.SimulationStd, out int fallbackId, typeof(FakeSwCommandsEnum))
            && fallbackId == 3433,
            "SwCommandWhitelist falls back to SW 2026 default when member absent from enum type");

        // Reject arbitrary / unknown commands (out-of-range cast and arbitrary numeric/string inputs)
        var bogus = (SwKnownCommand)999999;
        Check(!SwCommandWhitelist.IsKnown(bogus)
            && !SwCommandWhitelist.TryResolveKnownCommandId(bogus, out int bogusId)
            && bogusId == 0,
            "SwCommandWhitelist rejects unknown cast SwKnownCommand value");

        foreach (var bad in new string?[] { null, "", "  ", "-2", "-1", "2801", "0", "swCommands_Exit", "RunMacro", "FileExit", "PmOK", "PmCancel", "SwiftAddTaStudy", "RecognizeFeatures" })
        {
            Check(!SwCommandWhitelist.TryParseKnownCommand(bad, out _),
                $"SwCommandWhitelist.TryParseKnownCommand rejects arbitrary input '{bad ?? "<null>"}'");
        }

        Check(SwCommandWhitelist.TryParseKnownCommand("simulationstd", out var parsed) && parsed == SwKnownCommand.SimulationStd,
            "SwCommandWhitelist.TryParseKnownCommand accepts Simulation editions");
    }

    static void TestEventsPolicyAndThrottling()
    {
        // Verify expanded event coverage lists & opt-in separation
        var requiredApp = new[]
        {
            "ActiveDocChangeNotify", "FileOpenPostNotify", "FileNewNotify2", "CommandCloseNotify",
            "CommandOpenPreNotify", "ActiveModelDocChangeNotify", "FileCloseNotify", "DocumentLoadNotify2",
            "BackgroundProcessingStartNotify", "BackgroundProcessingEndNotify", "DestroyNotify"
        };
        Check(requiredApp.All(e => SwEventPolicy.DefaultAppEvents.Contains(e, StringComparer.Ordinal)),
            "DefaultAppEvents includes all 11 DSldWorksEvents");
        Check(!SwEventPolicy.DefaultAppEvents.Contains("OnIdleNotify", StringComparer.Ordinal)
            && SwEventPolicy.OptInAppEvents.Contains("OnIdleNotify", StringComparer.Ordinal),
            "OnIdleNotify is strictly opt-in (excluded from DefaultAppEvents)");

        var requiredCommonDoc = new[]
        {
            "RegenPostNotify", "NewSelectionNotify", "ClearSelectionsNotify", "FileSavePostNotify", "DestroyNotify2",
            "ActiveConfigChangePostNotify", "AddItemNotify", "DeleteItemNotify", "RenameItemNotify",
            "UndoPostNotify", "RedoPostNotify",
            "AddCustomPropertyNotify", "ChangeCustomPropertyNotify", "DeleteCustomPropertyNotify"
        };
        Check(requiredCommonDoc.All(e => SwEventPolicy.CommonDocumentEvents.Contains(e, StringComparer.Ordinal)),
            "CommonDocumentEvents includes all 14 part/assembly/drawing events");

        var requiredAsm = new[]
        {
            "AddMatePostNotify", "ComponentConfigurationChangeNotify",
            "BeginInContextEditNotify", "EndInContextEditNotify"
        };
        Check(requiredAsm.All(e => SwEventPolicy.AssemblyOnlyEvents.Contains(e, StringComparer.Ordinal)),
            "AssemblyOnlyEvents includes all 4 assembly-specific events");

        var requiredDrw = new[]
        {
            "ActivateSheetPostNotify", "ViewNewNotify", "ViewPositionChangeNotify"
        };
        Check(requiredDrw.All(e => SwEventPolicy.DrawingOnlyEvents.Contains(e, StringComparer.Ordinal)),
            "DrawingOnlyEvents includes all 3 drawing-specific events");

        var requiredView = new[]
        {
            "DisplayModeChangePostNotify", "UserClearSelectionsNotify", "DestroyNotify2", "ViewChangeNotify"
        };
        Check(requiredView.All(e => SwEventPolicy.OptInModelViewEvents.Contains(e, StringComparer.Ordinal)),
            "OptInModelViewEvents includes all 4 safe DModelViewEvents");
        Check(!SwEventPolicy.OptInModelViewEvents.Intersect(SwEventPolicy.ForbiddenModelViewEvents, StringComparer.Ordinal).Any(),
            "OptInModelViewEvents never subscribes to per-frame repaint/render events");

        // Throttle intervals & always-return-0 semantics
        Check(SwEventPolicy.IdleThrottleMs >= 1000 && SwEventPolicy.ViewChangeThrottleMs >= 500,
            "Throttle minimums satisfy Idle>=1000ms and ViewChange>=500ms");

        var idleThrottle = new SwEventPolicy.EventThrottle(SwEventPolicy.IdleThrottleMs);
        int idleEmitted = 0;
        Check(SwEventPolicy.EmitThrottledZero(idleThrottle, 10_000, () => idleEmitted++) == 0 && idleEmitted == 1,
            "OnIdleNotify first tick emits and returns 0");
        Check(SwEventPolicy.EmitThrottledZero(idleThrottle, 10_500, () => idleEmitted++) == 0 && idleEmitted == 1,
            "OnIdleNotify within 1000ms is throttled and still returns 0");
        Check(SwEventPolicy.EmitThrottledZero(idleThrottle, 10_999, () => idleEmitted++) == 0 && idleEmitted == 1,
            "OnIdleNotify at 999ms delta is throttled and still returns 0");
        Check(SwEventPolicy.EmitThrottledZero(idleThrottle, 11_000, () => idleEmitted++) == 0 && idleEmitted == 2,
            "OnIdleNotify at >=1000ms delta emits again and returns 0");
        idleThrottle.Reset();
        Check(SwEventPolicy.EmitThrottledZero(idleThrottle, 11_010, () => idleEmitted++) == 0 && idleEmitted == 3,
            "OnIdleNotify after Reset emits immediately and returns 0");

        var viewThrottle = new SwEventPolicy.EventThrottle(SwEventPolicy.ViewChangeThrottleMs);
        int viewEmitted = 0;
        Check(SwEventPolicy.EmitThrottledZero(viewThrottle, 5_000, () => viewEmitted++) == 0 && viewEmitted == 1,
            "ViewChangeNotify first tick emits and returns 0");
        Check(SwEventPolicy.EmitThrottledZero(viewThrottle, 5_499, () => viewEmitted++) == 0 && viewEmitted == 1,
            "ViewChangeNotify within 500ms is throttled and still returns 0");
        Check(SwEventPolicy.EmitThrottledZero(viewThrottle, 5_500, () => viewEmitted++) == 0 && viewEmitted == 2,
            "ViewChangeNotify at >=500ms delta emits again and returns 0");
    }

    static void TestDocumentManagerServiceOffline()
    {
        // Environment variable key reading (only SW_DM_LICENSE_KEY, never hardcoded)
        Check(DocumentManagerService.ReadLicenseKey(_ => null) is null
            && DocumentManagerService.ReadLicenseKey(_ => "") is null
            && DocumentManagerService.ReadLicenseKey(_ => "   \t ") is null
            && DocumentManagerService.ReadLicenseKey(k => k == "SW_DM_LICENSE_KEY" ? "  USER-TEST-KEY  " : null) == "USER-TEST-KEY",
            "DocumentManagerService.ReadLicenseKey trims valid key and treats empty/whitespace as unset");

        // Status evaluation & graceful degradation JSON when SW_DM_LICENSE_KEY is absent
        var missingKeyStatus = DocumentManagerService.EvaluateStatus(
            registered: true,
            dllPath: @"C:\Program Files\Common Files\SOLIDWORKS Shared\swdocumentmgr.dll",
            dllExists: true,
            interopAvailable: true,
            licenseKey: null);
        Check(!missingKeyStatus.Available
            && missingKeyStatus.Registered
            && missingKeyStatus.InteropAvailable
            && !missingKeyStatus.LicenseKeyConfigured
            && missingKeyStatus.Reason == "missing_or_invalid_dm_license_key"
            && missingKeyStatus.SupportedActions.SequenceEqual(["status", "read", "set_property", "delete_property", "thumbnail"]),
            "EvaluateStatus reports missing_or_invalid_dm_license_key when SW_DM_LICENSE_KEY is unset");

        var unavailableRead = DocumentManagerService.BuildUnavailableReadPayload(
            "read", @"C:\Models\sample.sldprt", missingKeyStatus, openErrorCode: 5);
        string jsonText = JsonSerializer.Serialize(unavailableRead);
        using (var doc = JsonDocument.Parse(jsonText))
        {
            var root = doc.RootElement;
            Check(!root.GetProperty("available").GetBoolean()
                && root.GetProperty("reason").GetString() == "missing_or_invalid_dm_license_key"
                && root.GetProperty("openErrorCode").GetInt32() == 5
                && !root.GetProperty("licenseKeyConfigured").GetBoolean()
                && root.GetProperty("fallbackHint").GetString()!.Contains("SW_DM_LICENSE_KEY", StringComparison.Ordinal)
                && root.GetProperty("fallbackHint").GetString()!.Contains("sw_document_open", StringComparison.Ordinal),
                "BuildUnavailableReadPayload produces structured graceful degradation JSON");
        }

        // Status when unregistered or interop missing vs ready
        var notReg = DocumentManagerService.EvaluateStatus(false, null, false, true, "KEY");
        var noInterop = DocumentManagerService.EvaluateStatus(true, "x.dll", true, false, "KEY");
        var ready = DocumentManagerService.EvaluateStatus(true, "x.dll", true, true, "KEY");
        Check(!notReg.Available && notReg.Reason == "swdocumentmgr_not_registered"
            && !noInterop.Available && noInterop.Reason == "swdocumentmgr_interop_missing"
            && ready.Available && ready.Reason is null && ready.LicenseKeyConfigured,
            "EvaluateStatus distinguishes registration, interop, and ready states");

        // Document extension & custom property type codes
        Check(DocumentManagerService.ResolveDocumentTypeCode(@"C:\a.SLDPRT") == 1
            && DocumentManagerService.ResolveDocumentTypeCode(@"C:\a.sldasm") == 2
            && DocumentManagerService.ResolveDocumentTypeCode(@"C:\a.slddrw") == 3
            && DocumentManagerService.ResolveCustomPropertyTypeCode("text") == 30
            && DocumentManagerService.ResolveCustomPropertyTypeCode("number") == 3
            && DocumentManagerService.ResolveCustomPropertyTypeCode("yesno") == 11
            && DocumentManagerService.ResolveCustomPropertyTypeCode("date") == 64
            && DocumentManagerService.ResolveCustomPropertyTypeCode("equation") == 105,
            "DocumentManagerService maps SW extensions and custom property type codes accurately");

        // Temp directory checks for write preconditions & thumbnail overwrite protection
        string tempDir = Path.Combine(Path.GetTempPath(), $"batch8a-dm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string fakePart = Path.Combine(tempDir, "sample.sldprt");
            File.WriteAllBytes(fakePart, [0x01, 0x02]);
            string existingPng = Path.Combine(tempDir, "existing.png");
            File.WriteAllBytes(existingPng, [0x89, 0x50, 0x4E, 0x47]);
            string newPng = Path.Combine(tempDir, "fresh.png");

            // Write operation rejected when confirm=false
            bool noConfirmRejected = false;
            try { DocumentManagerService.ValidateWritePreconditions("set_property", fakePart, "PartNo", "P-01", false, ready); }
            catch (ArgumentException) { noConfirmRejected = true; }
            Check(noConfirmRejected, "DocumentManagerService write rejects confirm=false");

            // Write operation rejected when SW_DM_LICENSE_KEY missing
            bool noKeyRejected = false;
            try { DocumentManagerService.ValidateWritePreconditions("set_property", fakePart, "PartNo", "P-01", true, missingKeyStatus); }
            catch (InvalidOperationException ex)
            {
                noKeyRejected = ex.Message.Contains("SW_DM_LICENSE_KEY", StringComparison.Ordinal)
                    && ex.Message.Contains("sw_document_open", StringComparison.Ordinal);
            }
            Check(noKeyRejected, "DocumentManagerService write throws actionable error when SW_DM_LICENSE_KEY is missing");

            // Thumbnail refuses to overwrite existing file
            bool overwriteRejected = false;
            try { _ = DocumentManagerService.ValidateThumbnailOutputPath(existingPng); }
            catch (ArgumentException) { overwriteRejected = true; }
            Check(overwriteRejected, "DocumentManagerService thumbnail refuses to overwrite existing PNG");

            // Thumbnail refuses non-PNG extension
            bool nonPngRejected = false;
            try { _ = DocumentManagerService.ValidateThumbnailOutputPath(Path.Combine(tempDir, "out.bmp")); }
            catch (ArgumentException) { nonPngRejected = true; }
            Check(nonPngRejected, "DocumentManagerService thumbnail refuses non-.png extension");

            // Thumbnail accepts new PNG path in existing directory
            Check(DocumentManagerService.ValidateThumbnailOutputPath(newPng) == Path.GetFullPath(newPng),
                "DocumentManagerService thumbnail accepts non-existing .png path in existing directory");

            // Relative path rejected
            bool relRejected = false;
            try { _ = DocumentManagerService.ValidateExistingDocumentPath("relative.sldprt"); }
            catch (ArgumentException) { relRejected = true; }
            Check(relRejected, "DocumentManagerService rejects relative document paths");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static void TestToolRegistryDocMgrContract()
    {
        Check(ToolRegistry.LegacyMap.Count == 91,
            $"ToolRegistry.LegacyMap registers exactly 91 tools (actual={ToolRegistry.LegacyMap.Count})");
        Check(ToolRegistry.LegacyMap.TryGetValue("sw_docmgr", out var mapped)
            && mapped.Group == "doc"
            && mapped.Action == "headless",
            "ToolRegistry maps sw_docmgr -> doc headless");

        var fullCommands = ToolRegistry.LegacyMap.Values
            .Select(v => $"{v.Group} {v.Action}")
            .ToArray();
        Check(fullCommands.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 91,
            "All 91 ToolRegistry CLI commands are unique");
        Check(ToolRegistry.LegacyMap.Values.Count(v => v.Group == "doc") == 16,
            "doc command group contains exactly 16 tools after adding doc headless and doc bridge");
    }
}
