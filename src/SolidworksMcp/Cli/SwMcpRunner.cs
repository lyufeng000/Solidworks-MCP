using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace SolidworksMcp.Cli;

internal static class SwMcpRunner
{
    static SafeFileHandle? nulRedirectHandle;

    // The native Flow field reader logs directly to stdout, even during DLL unload.
    // Keep a private non-inheritable copy of the JSON-RPC pipe for the transport and
    // route ordinary managed, Win32 and Universal CRT writes to stderr (or NUL when
    // launched under a Windows GUI host without a separate stderr handle).
    static Stream OpenProtocolOutput()
    {
        if (!OperatingSystem.IsWindows() || !Console.IsOutputRedirected)
            return Console.OpenStandardOutput();

        var process = GetCurrentProcess();
        var stdout = GetStdHandle(-11);
        if (stdout == IntPtr.Zero || stdout == new IntPtr(-1))
            return Console.OpenStandardOutput();

        if (!DuplicateHandle(process, stdout, process, out var pipe, 0, false, 2))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法保留 MCP 输出管道。");

        var stderr = GetStdHandle(-12);
        bool missing = stderr == IntPtr.Zero || stderr == new IntPtr(-1);
        bool merged = !missing && (stderr == stdout ||
            (OperatingSystem.IsWindowsVersionAtLeast(10) && CompareObjectHandles(stdout, stderr)));
        bool hasSeparateStderr = !missing && !merged;

        try
        {
            if (hasSeparateStderr)
            {
                Console.SetOut(Console.Error);
                if (DuplicateDescriptor(2, 1) == 0 && SetStdHandle(-11, stderr))
                    return new FileStream(pipe, FileAccess.Write);
            }

            // Windows GUI hosts may launch MCP servers with stdout piped and no separate stderr.
            // Redirect stdout (managed, Win32, and UCRT fd 1) to NUL instead of refusing to start.
            const uint GENERIC_WRITE = 0x40000000;
            const uint FILE_SHARE_READ_WRITE = 0x00000003;
            const uint OPEN_EXISTING = 3;
            const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

            var nul = CreateFileW("NUL", GENERIC_WRITE, FILE_SHARE_READ_WRITE, IntPtr.Zero,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
            if (nul.IsInvalid) throw new IOException("无法打开 NUL，不能隔离协议输出。");
            nulRedirectHandle = nul;
            Console.SetOut(TextWriter.Null);
            if (!hasSeparateStderr) Console.SetError(TextWriter.Null);
            if (!SetStdHandle(-11, nul.DangerousGetHandle()) ||
                (!hasSeparateStderr && !SetStdHandle(-12, nul.DangerousGetHandle())))
                throw new IOException("无法隔离 Win32 协议输出。");
            if (!DuplicateHandle(process, nul.DangerousGetHandle(), process, out var copy, 0, false, 2))
                throw new IOException("复制 NUL 句柄失败。");
            using (copy)
            {
                int fd = OpenOsfHandle(copy.DangerousGetHandle(), 1);
                if (fd < 0) throw new IOException("无法建立 UCRT 输出描述符。");
                copy.SetHandleAsInvalid();
                try
                {
                    if ((fd != 1 && DuplicateDescriptor(fd, 1) != 0) ||
                        (!hasSeparateStderr && fd != 2 && DuplicateDescriptor(fd, 2) != 0))
                        throw new IOException("无法隔离 UCRT 协议输出。");
                }
                finally { if (fd != 1 && (hasSeparateStderr || fd != 2)) CloseDescriptor(fd); }
            }
            return new FileStream(pipe, FileAccess.Write);
        }
        catch { pipe.Dispose(); throw; }
    }

    [DllImport("kernelbase.dll")] static extern bool CompareObjectHandles(IntPtr first, IntPtr second);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern bool SetStdHandle(int id, IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DuplicateHandle(IntPtr process, IntPtr handle, IntPtr targetProcess,
        out SafeFileHandle copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
    [DllImport("ucrtbase.dll", EntryPoint = "_dup2", CallingConvention = CallingConvention.Cdecl)]
    static extern int DuplicateDescriptor(int source, int destination);
    [DllImport("ucrtbase.dll", EntryPoint = "_open_osfhandle", CallingConvention = CallingConvention.Cdecl)]
    static extern int OpenOsfHandle(IntPtr osfhandle, int flags);
    [DllImport("ucrtbase.dll", EntryPoint = "_close", CallingConvention = CallingConvention.Cdecl)]
    static extern int CloseDescriptor(int fd);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int PrintCatalogStats()
    {
        SwCompatibility.VerifyInstalledInterop();
        Console.WriteLine(JsonSerializer.Serialize(new ApiCatalog().Statistics(), CliJson.Compact));
        return CliExitCodes.Ok;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<int> RunMcpServerAsync(string[] args)
    {
        if (args.Any(a => a is "--help" or "-h"))
        {
            CliHelp.PrintMcpHelp();
            return CliExitCodes.Ok;
        }

        SwCompatibility.VerifyInstalledInterop();
        using var output = OpenProtocolOutput();
        ProcessLedger.Local.CheckOnStartup();
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton<ApiCatalog>();
        builder.Services.AddSingleton<SwWorker>();
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "SolidworksMcp", Version = CliApp.ProductVersion };
        }).WithStreamServerTransport(Console.OpenStandardInput(), output)
          .WithTools<SwTools>()
          .WithRequestFilters(filters => filters.AddListToolsFilter(next => async (context, ct) =>
          {
              var result = await next(context, ct);
              foreach (var tool in result.Tools)
              {
                  var label = ExperimentalFeatures.Label(tool.Name);
                  if (label.Length > 0 && tool.Description?.StartsWith(label, StringComparison.Ordinal) != true)
                      tool.Description = label + tool.Description;
              }
              return result;
          }));
        await builder.Build().RunAsync();
        return CliExitCodes.Ok;
    }
}
