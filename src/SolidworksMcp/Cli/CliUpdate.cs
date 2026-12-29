using System.Diagnostics;
using System.Text.Json;

namespace SolidworksMcp.Cli;

// The same self-contained updater is distributed with the Skill for older or broken installations.
internal static class CliUpdate
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0 || args.Any(x => x is "--help" or "-h"))
        {
            CliHelp.PrintUpdateHelp();
            return CliExitCodes.Ok;
        }

        string operation = args[0].ToLowerInvariant();
        if (operation is not ("status" or "history" or "rollback" or "cleanup" or "check" or "plan"
            or "apply" or "repair" or "policy" or "agent"))
            throw new CliArgumentException($"未知更新命令 {operation}。", "sw update --help");

        var options = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["Action"] = operation };
        for (int i = 1; i < args.Length; i++)
        {
            string name = args[i];
            if (name == "--json") continue;
            bool flag = name is "--if-due" or "--migrate" or "--skip-skill";
            if (!flag && name is not ("--bin-dir" or "--skill-target" or "--mode" or "--version" or "--from-zip"
                or "--expected-sha256" or "--channel" or "--policy"))
                throw new CliArgumentException($"未知更新参数 {name}。", "sw update --help");
            if (!flag && (i + 1 == args.Length || args[i + 1].StartsWith('-') || string.IsNullOrWhiteSpace(args[i + 1])))
                throw new CliArgumentException($"{name} 缺少值。");
            if (!options.TryAdd(name[2..].Replace("-", ""), flag ? true : args[++i]))
                throw new CliArgumentException($"参数重复 {name}。");
        }

        // Bind to this installation. An unrelated sw.exe on PATH must never select the update target.
        string app = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
        string receipt = Path.Combine(app, ".solidworks-managed.json");
        if (File.Exists(receipt))
        {
            using var record = JsonDocument.Parse(File.ReadAllBytes(receipt));
            if (record.RootElement.TryGetProperty("entryDir", out var dir) && dir.GetString() is string bin)
                options.TryAdd("BinDir", bin);
            options["CallerApp"] = app;
        }
        else if (!options.ContainsKey("BinDir"))
            throw new CliArgumentException("未找到安装清单。请指定 --bin-dir 或使用独立 update.ps1。");

        // Use a fixed PowerShell command. Only the embedded script goes through stdin.
        // User-supplied values are deserialized as data, never interpreted as switches or code.
        // Resolve from absolute PATH entries only. Never search the current drawing directory.
        string? shell = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(path => path.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(path => Path.Combine(path, "pwsh.exe")).FirstOrDefault(File.Exists);
        if (shell == null)
        {
            CliJson.WriteErrorJson("更新需要 64 位 PowerShell 7（pwsh.exe）。", CliExitCodes.ExecutionError, "pwsh_required");
            return CliExitCodes.ExecutionError;
        }
        var psi = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardInput = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false) };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "[Console]::InputEncoding=[Text.UTF8Encoding]::new($false); " +
            "$p=ConvertFrom-Json -AsHashtable -InputObject $env:SW_UPDATE_ARGS; " +
            "Remove-Item Env:SW_UPDATE_ARGS; & ([scriptblock]::Create([Console]::In.ReadToEnd())) @p" })
            psi.ArgumentList.Add(arg);
        psi.Environment["SW_UPDATE_ARGS"] = JsonSerializer.Serialize(options);
        try
        {
            using var script = typeof(CliUpdate).Assembly.GetManifestResourceStream("Solidworks.Update.ps1")!;
            using var child = Process.Start(psi)!;
            await script.CopyToAsync(child.StandardInput.BaseStream);
            child.StandardInput.Close();
            await child.WaitForExitAsync();
            return child.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            CliJson.WriteErrorJson("更新需要 64 位 PowerShell 7（pwsh.exe）。", CliExitCodes.ExecutionError, "pwsh_required");
            return CliExitCodes.ExecutionError;
        }
    }
}
