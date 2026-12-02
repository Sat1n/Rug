#nullable enable
using System.Runtime.InteropServices;
using System.Text;

namespace Rug.Cli;

/// <summary>
/// Process-scoped guard used at the CLI native boundary to redirect native Win32/CRT stderr
/// (both Release ucrtbase.dll and Debug ucrtbased.dll, plus Win32 STD_ERROR_HANDLE for lazily
/// loaded CRT modules) to NUL during native OpenCV/libpng calls so raw native warnings/errors
/// never corrupt the CLI stderr / --json contract.
/// </summary>
internal sealed class NativeStderrScope : IDisposable
{
    private const int StdErrorHandle = -12;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x00000001 | 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;
    private const int OWrOnly = 0x0001;
    private static readonly nint InvalidHandleValue = new(-1);

    private static readonly string[] CrtModules = ["ucrtbase.dll", "ucrtbased.dll"];

    private readonly nint _originalStdErrHandle;
    private readonly nint _stdErrNulHandle;
    private readonly bool _restoredStdHandleNeeded;
    private readonly List<CrtRedirect> _crtRedirects = [];
    private bool _disposed;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint AcrtIobFuncDelegate(uint index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int FflushDelegate(nint stream);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DupDelegate(int fd);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Dup2Delegate(int fd1, int fd2);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CloseDelegate(int fd);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int OpenOsfHandleDelegate(nint osfHandle, int flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetOsfHandleDelegate(int fd);

    private sealed record CrtRedirect(
        string ModuleName,
        nint ModuleHandle,
        int SavedFd,
        AcrtIobFuncDelegate GetIob,
        FflushDelegate Fflush,
        Dup2Delegate Dup2,
        CloseDelegate Close,
        GetOsfHandleDelegate GetOsfHandle);

    private NativeStderrScope()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Capture the true original Win32 STD_ERROR_HANDLE BEFORE any CRT _dup2 call updates it.
        _originalStdErrHandle = GetStdHandle(StdErrorHandle);

        // 1. Redirect fd 2 in every currently loaded UCRT (Release ucrtbase.dll and/or Debug ucrtbased.dll).
        foreach (string moduleName in CrtModules)
        {
            nint hMod = GetModuleHandleW(moduleName);
            if (hMod == 0) continue;

            CrtRedirect? redirect = TryRedirectCrtStderr(moduleName, hMod);
            if (redirect is not null)
                _crtRedirects.Add(redirect);
        }

        // 2. Point Win32 STD_ERROR_HANDLE to NUL so any CRT loaded lazily during the native
        //    call (e.g. ucrtbased.dll on the first Debug Rug.Core.dll load) initializes its fd 2 to NUL.
        _stdErrNulHandle = OpenNulHandle();
        if (_stdErrNulHandle != 0 && _stdErrNulHandle != InvalidHandleValue)
        {
            if (SetStdHandle(StdErrorHandle, _stdErrNulHandle))
            {
                _restoredStdHandleNeeded = true;
            }
            else
            {
                CloseHandle(_stdErrNulHandle);
                _stdErrNulHandle = 0;
            }
        }
    }

    public static NativeStderrScope Enter() => new();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (!OperatingSystem.IsWindows())
            return;

        // Flush stderr in every loaded UCRT (including any CRT loaded lazily during the native call)
        // BEFORE restoring fd 2 so no buffered native warnings leak on exit.
        foreach (string moduleName in CrtModules)
        {
            nint hMod = GetModuleHandleW(moduleName);
            if (hMod != 0)
                TryFlushCrtStderr(hMod);
        }

        nint restoredStdErrHandle = 0;
        for (int i = _crtRedirects.Count - 1; i >= 0; i--)
        {
            CrtRedirect r = _crtRedirects[i];
            try
            {
                r.Dup2(r.SavedFd, 2);
                r.Close(r.SavedFd);
                nint h = r.GetOsfHandle(2);
                if (h != 0 && h != InvalidHandleValue)
                    restoredStdErrHandle = h;
            }
            catch
            {
                // Best-effort restoration.
            }
        }
        bool hadCrtRedirects = _crtRedirects.Count > 0;
        _crtRedirects.Clear();

        if (hadCrtRedirects && restoredStdErrHandle != 0)
        {
            SetStdHandle(StdErrorHandle, restoredStdErrHandle);
            try
            {
                Stream refreshed = Console.OpenStandardError();
                Console.SetError(new StreamWriter(refreshed, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true });
            }
            catch
            {
                // Best-effort refresh of managed Console.Error.
            }
        }
        else if (_restoredStdHandleNeeded)
        {
            SetStdHandle(StdErrorHandle, _originalStdErrHandle);
        }

        if (_stdErrNulHandle != 0 && _stdErrNulHandle != InvalidHandleValue)
        {
            CloseHandle(_stdErrNulHandle);
        }
    }

    private static CrtRedirect? TryRedirectCrtStderr(string moduleName, nint hMod)
    {
        nint pIob = GetProcAddress(hMod, "__acrt_iob_func");
        nint pFflush = GetProcAddress(hMod, "fflush");
        nint pDup = GetProcAddress(hMod, "_dup");
        nint pDup2 = GetProcAddress(hMod, "_dup2");
        nint pClose = GetProcAddress(hMod, "_close");
        nint pOpenOsf = GetProcAddress(hMod, "_open_osfhandle");
        nint pGetOsf = GetProcAddress(hMod, "_get_osfhandle");
        if (pIob == 0 || pFflush == 0 || pDup == 0 || pDup2 == 0 || pClose == 0 || pOpenOsf == 0 || pGetOsf == 0)
            return null;

        var getIob = Marshal.GetDelegateForFunctionPointer<AcrtIobFuncDelegate>(pIob);
        var fflush = Marshal.GetDelegateForFunctionPointer<FflushDelegate>(pFflush);
        var dup = Marshal.GetDelegateForFunctionPointer<DupDelegate>(pDup);
        var dup2 = Marshal.GetDelegateForFunctionPointer<Dup2Delegate>(pDup2);
        var close = Marshal.GetDelegateForFunctionPointer<CloseDelegate>(pClose);
        var openOsf = Marshal.GetDelegateForFunctionPointer<OpenOsfHandleDelegate>(pOpenOsf);
        var getOsf = Marshal.GetDelegateForFunctionPointer<GetOsfHandleDelegate>(pGetOsf);

        nint stderrStream = getIob(2);
        if (stderrStream != 0)
            fflush(stderrStream);

        int savedFd = dup(2);
        if (savedFd < 0)
            return null;

        nint nulHandle = OpenNulHandle();
        if (nulHandle == 0 || nulHandle == InvalidHandleValue)
        {
            close(savedFd);
            return null;
        }

        int nulFd = openOsf(nulHandle, OWrOnly);
        if (nulFd < 0)
        {
            CloseHandle(nulHandle);
            close(savedFd);
            return null;
        }

        // Ownership of nulHandle transferred to nulFd; closing nulFd releases it after dup2 duplicates into fd 2.
        int rc = dup2(nulFd, 2);
        close(nulFd);
        if (rc != 0)
        {
            close(savedFd);
            return null;
        }

        return new CrtRedirect(moduleName, hMod, savedFd, getIob, fflush, dup2, close, getOsf);
    }

    private static void TryFlushCrtStderr(nint hMod)
    {
        nint pIob = GetProcAddress(hMod, "__acrt_iob_func");
        nint pFflush = GetProcAddress(hMod, "fflush");
        if (pIob == 0 || pFflush == 0) return;

        var getIob = Marshal.GetDelegateForFunctionPointer<AcrtIobFuncDelegate>(pIob);
        var fflush = Marshal.GetDelegateForFunctionPointer<FflushDelegate>(pFflush);
        nint stderrStream = getIob(2);
        if (stderrStream != 0)
            fflush(stderrStream);
    }

    private static nint OpenNulHandle() =>
        CreateFileW("NUL", GenericWrite, FileShareReadWrite, 0, OpenExisting, FileAttributeNormal, 0);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetStdHandle(int nStdHandle, nint hHandle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
