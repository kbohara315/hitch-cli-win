using System.Runtime.InteropServices;

namespace Hitch.Terminals;

/// <summary>
/// Blittable kernel32 declarations (x64 layout noted per struct). BOOL is declared as int and compared with 0, so no
/// marshalling stubs are involved. Only functions whose last error is read use SetLastError.
/// </summary>
internal static unsafe class WindowsNative
{
    public const int StdInputHandle = -10;
    public const int StdOutputHandle = -11;
    public const uint ExtendedStartupInfoPresent = 0x00080000;
    public const uint CreateUnicodeEnvironment = 0x00000400;
    public const nint ProcThreadAttributePseudoConsole = 0x00020016;
    public const nint ProcThreadAttributeHandleList = 0x00020002;
    public const uint HandleFlagInherit = 0x00000001;
    public const int StartfUseStdHandles = 0x00000100;
    public const uint SnapProcess = 0x00000002;
    public const uint ProcessQueryLimitedInformation = 0x1000;
    public const uint Infinite = 0xFFFFFFFF;
    public const uint WaitObject0 = 0;

    /// <summary>COORD, 4 bytes, passed by value (one 32-bit register on x64).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Coord
    {
        public short X;
        public short Y;
        public Coord(short x, short y) { X = x; Y = y; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SmallRect
    {
        public short Left;
        public short Top;
        public short Right;
        public short Bottom;
    }

    /// <summary>CONSOLE_SCREEN_BUFFER_INFO: 22 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ConsoleScreenBufferInfo
    {
        public Coord Size;
        public Coord CursorPosition;
        public ushort Attributes;
        public SmallRect Window;
        public Coord MaximumWindowSize;
    }

    /// <summary>STARTUPINFOW: 104 bytes on x64.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfo
    {
        public int Cb;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public nint Reserved2Pointer;
        public nint StandardInput;
        public nint StandardOutput;
        public nint StandardError;
    }

    /// <summary>STARTUPINFOEXW: 112 bytes on x64.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public nint AttributeList;
    }

    /// <summary>PROCESS_INFORMATION: 24 bytes on x64.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    /// <summary>PROCESSENTRY32W: 568 bytes on x64 (szExeFile at offset 44, 4 bytes tail padding).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        public fixed char ExeFile[260];
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int CreatePipe(out nint readPipe, out nint writePipe, nint attributes, uint size);

    [DllImport("kernel32.dll")]
    public static extern int CreatePseudoConsole(Coord size, nint input, nint output, uint flags, out nint pseudoConsole);

    [DllImport("kernel32.dll")]
    public static extern void ClosePseudoConsole(nint pseudoConsole);

    [DllImport("kernel32.dll")]
    public static extern int ResizePseudoConsole(nint pseudoConsole, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int UpdateProcThreadAttribute(nint list, uint flags, nint attribute, nint value, nuint size, nint previousValue, nint returnSize);

    [DllImport("kernel32.dll")]
    public static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", ExactSpelling = true, SetLastError = true)]
    public static extern int CreateProcess(char* applicationName, char* commandLine, nint processAttributes, nint threadAttributes, int inheritHandles, uint creationFlags, char* environment, char* currentDirectory, StartupInfoEx* startupInfo, ProcessInformation* processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int SetHandleInformation(nint handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int GetExitCodeProcess(nint process, uint* exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32.dll")]
    public static extern int ReadFile(nint file, byte* buffer, uint toRead, uint* read, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern int WriteFile(nint file, byte* buffer, uint toWrite, uint* written, nint overlapped);

    [DllImport("kernel32.dll", EntryPoint = "ReadConsoleW", ExactSpelling = true)]
    public static extern int ReadConsole(nint input, char* buffer, uint toRead, uint* read, nint inputControl);

    [DllImport("kernel32.dll")]
    public static extern int CancelIoEx(nint file, nint overlapped);

    [DllImport("kernel32.dll")]
    public static extern nint GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    public static extern int GetConsoleMode(nint handle, uint* mode);

    [DllImport("kernel32.dll")]
    public static extern int SetConsoleMode(nint handle, uint mode);

    [DllImport("kernel32.dll")]
    public static extern uint GetConsoleOutputCP();

    [DllImport("kernel32.dll")]
    public static extern int SetConsoleOutputCP(uint codePage);

    [DllImport("kernel32.dll")]
    public static extern int GetConsoleScreenBufferInfo(nint handle, ConsoleScreenBufferInfo* info);

    [DllImport("kernel32.dll")]
    public static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", ExactSpelling = true)]
    public static extern int Process32First(nint snapshot, ProcessEntry32* entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", ExactSpelling = true)]
    public static extern int Process32Next(nint snapshot, ProcessEntry32* entry);

    [DllImport("kernel32.dll")]
    public static extern nint OpenProcess(uint access, int inheritHandle, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true)]
    public static extern int QueryFullProcessImageName(nint process, uint flags, char* buffer, uint* size);
}
