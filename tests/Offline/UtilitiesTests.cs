using SolidworksMcp;

internal static class UtilitiesTests
{
    public static void Run()
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception(name);
            Console.WriteLine("PASS " + name);
        }

        static WallReport Simulate(string kind, Func<int, int> run, Action<WallAttempt>? change = null,
            Action<WallReport>? values = null)
        {
            int calls = 0;
            return WallReport.Run(kind, null, (report, attempt) =>
            {
                attempt.ToolStatus = attempt.InitStatus = attempt.BodyStatus = attempt.CloseStatus = 0;
                attempt.RunStatus = run(++calls);
                report.TotalSurfaceAreaMm2 = 5400;
                report.CriticalSurfaceAreaMm2 = calls == 1 ? 4800 : 360;
                report.MinThicknessMm = 3;
                report.MaxThicknessMm = 60;
                values?.Invoke(report);
                change?.Invoke(attempt);
            });
        }

        var thin = Simulate("thin", _ => 0);
        var recovered = Simulate("thick", n => n == 1 ? 12015 : 0);
        var pair = WallReport.Finish(true, thin, recovered);
        Check(pair.Status == "recovered" && pair.Diagnostic.Contains("12015")
            && recovered.Attempts.Count == 2 && recovered.Attempts[0].RunStatus == 12015
            && recovered.RunStatus == 0 && recovered.CriticalSurfaceAreaMm2 == 360,
            "Retry preserves the first status and uses the new thickness values");
        var last = Simulate("thick", n => n < 8 ? 12015 : 0);
        Check(last.Attempts.Count == 8 && last.Passed && last.Status == "recovered" && !last.RetryExhausted,
            "Eighth call may succeed without any further retry");
        var failed = Simulate("thick", n => n <= 8 ? 12015 : 0);
        Check(failed.Attempts.Count == 8 && failed.RetryExhausted && !failed.Passed && failed.Status == "unverified"
            && thin.Attempts.Count == 1, "Each mode has its own limit of eight calls including the initial call");
        foreach (bool strict in new[] { false, true })
        {
            try
            {
                WallReport.Finish(strict, thin, failed);
                throw new Exception("Exhausted wall analysis must fail even when fallback is enabled");
            }
            catch (UtilitiesException ex)
            {
                var result = System.Text.Json.JsonSerializer.SerializeToElement(ex.Report, System.Text.Json.JsonSerializerOptions.Web);
                Check(ex.Message.Contains("壁厚检查失败") && ex.Message.Contains("厚壁检查已达到 8 次")
                    && ex.Message.Contains("12015") && result.GetProperty("retryExhausted").GetBoolean()
                    && !result.GetProperty("passed").GetBoolean() && result.GetProperty("thin").GetProperty("passed").GetBoolean()
                    && result.GetProperty("thick").GetProperty("attempts").GetArrayLength() == 8,
                    $"Exhaustion is an explicit failure with full history (strict={strict})");
            }
        }
        var badData = Simulate("thick", _ => 0, values: r =>
        {
            if (r.Attempts.Count == 1) r.TotalSurfaceAreaMm2 = 0;
            if (r.Attempts.Count == 2) r.MinThicknessMm = 61;
        });
        Check(badData.Passed && badData.Attempts.Count == 3 && badData.Attempts.Take(2).All(a => a.DataError != null),
            "Zero total area and inverted thickness range trigger fresh reads even with status zero");
        var invalid = Simulate("thin", _ => 0, values: r => r.CriticalSurfaceAreaMm2 = 7000);
        Check(invalid.RetryExhausted && invalid.Attempts.Count == 8, "Invalid area is subject to the same cap");
        Check(Simulate("thin", _ => 0, values: r => r.CriticalSurfaceAreaMm2 = 0).Attempts.Count == 1,
            "Zero critical area alone is valid");
        var badRead = Simulate("thin", _ => 0, a => a.CheckRead("GetAnalysisDetails[1]", 12016));
        Check(badRead.RetryExhausted && badRead.Attempts.Count == 8 && badRead.Attempts.All(a => a.ReadErrors.Count == 1),
            "A failed getter triggers bounded retries and cannot count as native success");
        Check(Simulate("thick", _ => 12015, a => a.DataError = "empty report").Attempts.Count == 8,
            "A missing report does not suppress retries of 12015");
        var close = Simulate("thick", _ => 12015, a => a.CloseStatus = -1);
        Check(!close.Passed && close.Attempts.Count == 1, "Failed close blocks further attempts");
        Check(!Simulate("thin", _ => 0, a => a.InitStatus = -1).Passed
            && !Simulate("thin", _ => 0, a => a.BodyStatus = 12006).Passed
            && !Simulate("thin", _ => 0, a => a.Error = "report missing").Passed,
            "Setup failures and missing requested reports invalidate a pass");
        var pathError = Simulate("thin", _ => 15);
        Check(!pathError.Passed && pathError.Attempts.Count == 1, "Path errors are not retried as 12015");
        Check(Simulate("thick", _ => 12015, a => a.Error = "access denied").Attempts.Count == 1
            && Simulate("thick", _ => 12015, a => a.InitStatus = -1).Attempts.Count == 1
            && Simulate("thick", _ => 12015, a => a.BodyStatus = 12006).Attempts.Count == 1,
            "Setup and filesystem failures stop immediately even with 12015");

        var scratch = Directory.CreateTempSubdirectory("sw-utilities-test-");
        try
        {
            string direct = Path.Combine(scratch.FullName, "direct.htm");
            File.WriteAllText(direct, "file");
            string folder = Directory.CreateDirectory(Path.Combine(scratch.FullName, "compare.htm")).FullName;
            string index = Path.Combine(folder, "gtReportIndex.htm");
            File.WriteAllText(index, "");
            Check(UtilitiesFiles.Entry(folder) == null, "Empty report rejected");
            File.WriteAllText(index, "old");
            Check(UtilitiesFiles.Entry(direct) == direct && UtilitiesFiles.Entry(folder) == index, "File and directory report layouts");
            string fresh = UtilitiesFiles.Fresh(folder);
            Check(fresh != folder && UtilitiesFiles.Entry(fresh) == null && File.ReadAllText(index) == "old"
                && UtilitiesFiles.Fresh(direct) != direct, "Never accept a stale file or index as new output");
        }
        finally { scratch.Delete(recursive: true); }
    }
}
