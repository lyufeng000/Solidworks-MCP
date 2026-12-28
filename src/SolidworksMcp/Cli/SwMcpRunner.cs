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
        bool hasSeparateStderr = stderr != IntPtr.Zero && stderr != new IntPtr(-1) && stderr != stdout;

        try
        {
            if (hasSeparateStderr)
            {
                Console.SetOut(Console.Error);
                if (DuplicateDescriptor(2, 1) != 0 || !SetStdHandle(-11, stderr))
                    throw new IOException("无法隔离原生插件的标准输出。");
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
            if (!nul.IsInvalid)
            {
                nulRedirectHandle = nul;
                Console.SetOut(TextWriter.Null);
                if (stderr == IntPtr.Zero || stderr == new IntPtr(-1))
                    Console.SetError(TextWriter.Null);
                SetStdHandle(-11, nul.DangerousGetHandle());
                if (DuplicateHandle(process, nul.DangerousGetHandle(), process, out var nulForCrt, 0, false, 2))
                {
                    int fd = OpenOsfHandle(nulForCrt.DangerousGetHandle(), 0x0001 /* _O_WRONLY */);
                    if (fd >= 0)
                    {
                        nulForCrt.SetHandleAsInvalid(); // ownership transferred to UCRT fd
                        DuplicateDescriptor(fd, 1);
                        CloseDescriptor(fd);
                    }
                    else
                    {
                        nulForCrt.Dispose();
                    }
                }
            }
            else
            {
                Console.SetOut(TextWriter.Null);
            }
            return new FileStream(pipe, FileAccess.Write);
        }
        catch { pipe.Dispose(); throw; }
    }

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
        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Services.AddSingleton<ApiCatalog>();
        builder.Services.AddSingleton<SwWorker>();
        builder.Services.AddMcpServer(options =>
        {
            options.ServerInfo = new() { Name = "SolidworksMcp", Version = CliApp.ProductVersion };
        }).WithStreamServerTransport(Console.OpenStandardInput(), output).WithTools<SwTools>();
        await builder.Build().RunAsync();
        return CliExitCodes.Ok;
    }
}
