using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VDesk.Engines.Wsl;

/// <summary>
/// Native Windows 10/11 ConPTY (CreatePseudoConsole) wrapper.
/// Gives local processes (wsl.exe, powershell.exe, docker exec) a real xterm-256color TTY so bash prompts,
/// Tab completion, vim, htop, and window resizing work identically to Windows Terminal!
/// </summary>
public sealed class Win32ConPtySession : IDisposable
{
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint INFINITE = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe, ref SECURITY_ATTRIBUTES lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private IntPtr _hPC;
    private IntPtr _attrList;
    private IntPtr _hProcess;
    private IntPtr _hThread;
    private bool _disposed;

    public FileStream OutputReader { get; }
    public FileStream InputWriter { get; }
    public event Action? ProcessExited;

    private Win32ConPtySession(IntPtr hPC, IntPtr attrList, IntPtr hProcess, IntPtr hThread, SafeFileHandle hostRead, SafeFileHandle hostWrite)
    {
        _hPC = hPC;
        _attrList = attrList;
        _hProcess = hProcess;
        _hThread = hThread;
        OutputReader = new FileStream(hostRead, FileAccess.Read, 4096, isAsync: false);
        InputWriter = new FileStream(hostWrite, FileAccess.Write, 4096, isAsync: false);

        // Background wait on child process handle -> signals instant clean exit when 'exit' completes!
        _ = Task.Run(() =>
        {
            if (_hProcess != IntPtr.Zero)
            {
                _ = WaitForSingleObject(_hProcess, INFINITE);
                if (!_disposed)
                {
                    ProcessExited?.Invoke();
                }
            }
        });
    }

    public static Win32ConPtySession Start(string commandLine, short cols, short rows, string? workingDirectory = null)
    {
        var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 0 };
        if (!CreatePipe(out var ptyInputRead, out var hostInputWrite, ref sa, 0) ||
            !CreatePipe(out var hostOutputRead, out var ptyOutputWrite, ref sa, 0))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create ConPTY pipes.");
        }

        var size = new COORD { X = Math.Max((short)20, cols), Y = Math.Max((short)5, rows) };
        var hr = CreatePseudoConsole(size, ptyInputRead, ptyOutputWrite, 0, out var hPC);
        ptyInputRead.Dispose();
        ptyOutputWrite.Dispose();
        if (hr != 0)
        {
            hostInputWrite.Dispose();
            hostOutputRead.Dispose();
            throw new Win32Exception(hr, $"CreatePseudoConsole failed (0x{hr:X8}).");
        }

        var lpSize = IntPtr.Zero;
        _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref lpSize);
        var attrList = Marshal.AllocHGlobal(lpSize);
        if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref lpSize) ||
            !UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
        {
            Marshal.FreeHGlobal(attrList);
            ClosePseudoConsole(hPC);
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to configure ConPTY thread attribute.");
        }

        var siEx = new STARTUPINFOEX();
        siEx.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
        siEx.lpAttributeList = attrList;

        if (!CreateProcessW(
                null,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                bInheritHandles: false,
                EXTENDED_STARTUPINFO_PRESENT,
                IntPtr.Zero,
                workingDirectory,
                ref siEx,
                out var pi))
        {
            var err = Marshal.GetLastWin32Error();
            DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal(attrList);
            ClosePseudoConsole(hPC);
            hostInputWrite.Dispose();
            hostOutputRead.Dispose();
            throw new Win32Exception(err, $"CreateProcessW failed for '{commandLine}'.");
        }

        return new Win32ConPtySession(hPC, attrList, pi.hProcess, pi.hThread, hostOutputRead, hostInputWrite);
    }

    public void Resize(short cols, short rows)
    {
        if (_disposed || _hPC == IntPtr.Zero) return;
        _ = ResizePseudoConsole(_hPC, new COORD { X = Math.Max((short)20, cols), Y = Math.Max((short)5, rows) });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { InputWriter.Dispose(); } catch { /* ignore */ }
        try { OutputReader.Dispose(); } catch { /* ignore */ }

        if (_hPC != IntPtr.Zero)
        {
            ClosePseudoConsole(_hPC);
            _hPC = IntPtr.Zero;
        }

        if (_attrList != IntPtr.Zero)
        {
            DeleteProcThreadAttributeList(_attrList);
            Marshal.FreeHGlobal(_attrList);
            _attrList = IntPtr.Zero;
        }

        if (_hProcess != IntPtr.Zero)
        {
            _ = TerminateProcess(_hProcess, 0);
            _ = CloseHandle(_hProcess);
            _hProcess = IntPtr.Zero;
        }

        if (_hThread != IntPtr.Zero)
        {
            _ = CloseHandle(_hThread);
            _hThread = IntPtr.Zero;
        }
    }
}
