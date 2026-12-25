// PawnIo.cs — sourced VERBATIM from LibreHardwareMonitor 0.9.6
// (diag/ext/LibreHardwareMonitor-0.9.6/LibreHardwareMonitorLib/PawnIo/PawnIo.cs).
// License: MPL-2.0 (https://github.com/LibreHardwareMonitor/LibreHardwareMonitor).
// Ported into CoolControl for the validated SMN 0x59800 CPU-temperature source
// only; validated end-to-end in diag/PAWNIO_VALIDATION.md (diag/PawnIoProbe uses
// the same file). Documented adaptations, nothing else changed:
//   3. `#nullable disable` (LHM builds this file with nullable disabled; this
//      project enables it, and the pragma keeps the port byte-equivalent).
#nullable disable
//   1. CsWin32 (Windows.Win32 PInvoke) replaced by equivalent direct P/Invokes —
//      CreateFileW/DeviceIoControl with identical flags, and HRESULT_FROM_WIN32
//      inlined (0x80070000 | code) matching CsWin32's implementation.
//   2. `IsLoaded` property expression adapted (no C# 9 property-pattern support
//      in this build): `_handle is { IsInvalid: false, IsClosed: false }` became
//      the same boolean test written explicitly. Semantics identical.
// All IOCTL control codes, buffer layouts (32-char name + long[] payload),
// device path \\?\GLOBALROOT\Device\PawnIO, and share/creation flags are UNTOUCHED.
using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LibreHardwareMonitor.PawnIo;

public class PawnIo
{
    private const uint DEVICE_TYPE = 41394u << 16;
    private const int FN_NAME_LENGTH = 32;
    private const uint IOCTL_PIO_EXECUTE_FN = 0x841 << 2;
    private const uint IOCTL_PIO_LOAD_BINARY = 0x821 << 2;

    private readonly SafeFileHandle _handle;

    static PawnIo()
    {
        using RegistryKey subKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");

        if (Version.TryParse(subKey?.GetValue("DisplayVersion") as string, out Version version))
        {
            Version = version;
        }
        else
        {
            using RegistryKey registryKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

            using RegistryKey subKeyWow64 = registryKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");

            if (Version.TryParse(subKeyWow64?.GetValue("DisplayVersion") as string, out version))
            {
                Version = version;
            }
        }
    }

    private PawnIo(SafeFileHandle handle) => _handle = handle;

    /// <summary>
    /// Gets a value indicating whether PawnIO is installed on the system.
    /// </summary>
    public static bool IsInstalled => Version is not null;

    /// <summary>
    /// Retrieves the version information for the installed PawnIO.
    /// </summary>
    public static Version Version { get; }

    /// <summary>
    /// Gets a value indicating whether the underlying handle is currently valid and open.
    /// </summary>
    public bool IsLoaded => _handle is
    {
        IsInvalid: false,
        IsClosed: false
    };

    internal static unsafe PawnIo LoadModuleFromResource(Assembly assembly, string resourceName)
    {
        SafeFileHandle handle = PInvoke.CreateFile(@"\\?\GLOBALROOT\Device\PawnIO",
                                                   (uint)FileAccess.ReadWrite,
                                                   PInvoke.FILE_SHARE_MODE.FILE_SHARE_READ | PInvoke.FILE_SHARE_MODE.FILE_SHARE_WRITE,
                                                   null,
                                                   PInvoke.FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                                                   PInvoke.FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
                                                   null);

        if (handle.IsInvalid)
            return new PawnIo(null);

        using Stream stream = assembly.GetManifestResourceStream(resourceName);
        using MemoryStream memory = new();
        stream.CopyTo(memory);
        byte[] bin = memory.ToArray();

        fixed (byte* pIn = bin)
        {
            if (PInvoke.DeviceIoControl((PInvoke.HANDLE)handle.DangerousGetHandle(), (uint)ControlCode.LoadBinary, pIn, (uint)bin.Length, null, 0u, null, null))
                return new PawnIo(handle);
        }

        return new PawnIo(null);
    }

    public void Close()
    {
        if (IsLoaded)
            _handle.Close();
    }

    public unsafe long[] Execute(string name, long[] input, int outLength)
    {
        if (IsLoaded)
        {
            byte[] output = new byte[outLength * sizeof(long)];
            byte[] totalInput = new byte[(input.Length * sizeof(long)) + FN_NAME_LENGTH];
            Buffer.BlockCopy(Encoding.ASCII.GetBytes(name), 0, totalInput, 0, Math.Min(FN_NAME_LENGTH - 1, name.Length));
            Buffer.BlockCopy(input, 0, totalInput, FN_NAME_LENGTH, input.Length * sizeof(long));

            uint read = 0;

            fixed (byte* pIn = totalInput, pOut = output)
            {
                if (PInvoke.DeviceIoControl((PInvoke.HANDLE)_handle.DangerousGetHandle(), (uint)ControlCode.Execute, pIn, (uint)totalInput.Length, pOut, (uint)output.Length, &read, null))
                {
                    long[] outp = new long[read / sizeof(long)];
                    Buffer.BlockCopy(output, 0, outp, 0, (int)read);
                    return outp;
                }
            }
        }

        return new long[outLength];
    }

    public unsafe int ExecuteHr(string name, long[] inBuffer, uint inSize, long[] outBuffer, uint outSize, out uint returnSize)
    {
        if (inBuffer.Length < inSize)
            throw new ArgumentOutOfRangeException(nameof(inSize));

        if (outBuffer.Length < outSize)
            throw new ArgumentOutOfRangeException(nameof(outSize));

        if (!IsLoaded)
        {
            returnSize = 0;
            return 0;
        }

        uint read = 0;

        byte[] output = new byte[outSize * sizeof(long)];
        byte[] totalInput = new byte[(inSize * sizeof(long)) + FN_NAME_LENGTH];
        Buffer.BlockCopy(Encoding.ASCII.GetBytes(name), 0, totalInput, 0, Math.Min(FN_NAME_LENGTH - 1, name.Length));
        Buffer.BlockCopy(inBuffer, 0, totalInput, FN_NAME_LENGTH, inBuffer.Length * sizeof(long));

        fixed (byte* pIn = totalInput, pOut = output)
        {
            if (PInvoke.DeviceIoControl((PInvoke.HANDLE)_handle.DangerousGetHandle(), (uint)ControlCode.Execute, pIn, (uint)totalInput.Length, pOut, (uint)output.Length, &read, null))
            {
                Buffer.BlockCopy(output, 0, outBuffer, 0, Math.Min((int)read, outBuffer.Length * sizeof(long)));
                returnSize = read / sizeof(long);
                return 0;
            }
        }

        returnSize = 0;
        return PInvoke.HRESULT_FROM_WIN32((uint)Marshal.GetLastWin32Error());
    }

    private enum ControlCode : uint
    {
        LoadBinary = DEVICE_TYPE | IOCTL_PIO_LOAD_BINARY,
        Execute = DEVICE_TYPE | IOCTL_PIO_EXECUTE_FN
    }
}

// ---- LHM 0.9.6 CsWin32 PInvoke layer, re-expressed as direct P/Invokes ----
// Signatures and constants match Windows.Win32.PInvoke exactly.
internal static unsafe class PInvoke
{
    internal enum FILE_CREATION_DISPOSITION : uint { CREATE_NEW = 1, CREATE_ALWAYS = 2, OPEN_EXISTING = 3, OPEN_ALWAYS = 4, TRUNCATE_EXISTING = 5 }
    internal enum FILE_SHARE_MODE : uint { FILE_SHARE_NONE = 0, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, FILE_SHARE_DELETE = 4 }
    internal enum FILE_FLAGS_AND_ATTRIBUTES : uint { FILE_ATTRIBUTE_NORMAL = 0x80 }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SECURITY_ATTRIBUTES { public uint nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle; }

    // templateFile / overlapped are void* so the VERBATIM LHM call sites can
    // pass null unchanged (CsWin32 exposed them as pointer-optional params).
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    internal static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, FILE_SHARE_MODE shareMode,
        SECURITY_ATTRIBUTES* securityAttributes, FILE_CREATION_DISPOSITION creationDisposition,
        FILE_FLAGS_AND_ATTRIBUTES flagsAndAttributes, void* templateFile);

    [DllImport("kernel32", SetLastError = true)]
    internal static extern bool DeviceIoControl(HANDLE hDevice, uint ioControlCode, void* inBuffer, uint inBufferSize,
        void* outBuffer, uint outBufferSize, uint* bytesReturned, void* overlapped);

    [StructLayout(LayoutKind.Sequential)]
    internal struct HANDLE { public IntPtr Value; public HANDLE(IntPtr v) { Value = v; } public static implicit operator HANDLE(IntPtr v) => new(v); }

    internal static int HRESULT_FROM_WIN32(uint x) => x <= 0 ? (int)x : unchecked((int)(0x80070000u | (x & 0xFFFF)));}
