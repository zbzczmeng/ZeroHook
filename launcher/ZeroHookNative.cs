// ZeroHook Native Helpers - Pre-compiled P/Invoke & COM helpers for ZeroHook.exe
// Copyright (C) 2026 GS-ZeroHook and contributors
// SPDX-License-Identifier: GPL-3.0-only
//
// ZeroHook is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License, version 3, as published by the Free Software Foundation. It is distributed in the hope that it will be
// useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details: the LICENSE file at
// https://github.com/GS-ZeroHook/ZeroHook, or https://www.gnu.org/licenses/gpl-3.0.html
//
// Pre-compiling these helpers into ZeroHook.exe avoids spawning csc.exe at runtime (Add-Type) when opening
// Live DLL Hooks, PC Health Check, DPC & Latency Check, taskbar identity, or GPO fallback. Standalone
// ZeroHook.ps1 keeps the same definitions as lazy Add-Type fallbacks.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

// --- 1. StoreNative (junction target resolution) ---
namespace ZeroHook {
    public static class StoreNative {
        public const uint GENERIC_READ = 0x80000000;
        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint FILE_SHARE_DELETE = 0x00000004;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile
        );

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags
        );

        public static string ResolveFinalPath(string path) {
            if (string.IsNullOrWhiteSpace(path)) return path;
            try {
                using (SafeFileHandle h = CreateFileW(
                    path,
                    0,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero)) {
                    if (h.IsInvalid) return path;
                    StringBuilder sb = new StringBuilder(1024);
                    uint len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                    if (len == 0) return path;
                    if (len >= (uint)sb.Capacity) {
                        if (len > 32768u) return path;
                        sb.Clear();
                        sb.EnsureCapacity((int)len + 2);
                        len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                        if (len == 0 || len >= (uint)sb.Capacity) return path;
                    }
                    string resolved = sb.ToString();
                    if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) {
                        resolved = @"\\" + resolved.Substring(8);
                    } else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal)) {
                        resolved = resolved.Substring(4);
                    }
                    return string.IsNullOrWhiteSpace(resolved) ? path : resolved;
                }
            } catch {
                return path;
            }
        }
    }
}

// --- 2. LocalMachinePolicy (IGroupPolicyObject fallback) ---
namespace ZeroHook {
    [ComImport, Guid("EA502723-A23D-11D1-A7D3-0000F87571E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ILocalGroupPolicyObject {
        void New([MarshalAs(UnmanagedType.LPWStr)] string domain, [MarshalAs(UnmanagedType.LPWStr)] string displayName, uint flags);
        void OpenDSGPO([MarshalAs(UnmanagedType.LPWStr)] string path, uint flags);
        void OpenLocalMachineGPO(uint flags);
        void OpenRemoteMachineGPO([MarshalAs(UnmanagedType.LPWStr)] string computer, uint flags);
        void Save([MarshalAs(UnmanagedType.Bool)] bool machine, [MarshalAs(UnmanagedType.Bool)] bool add, ref Guid extension, ref Guid editor);
        void Delete();
        void GetName(IntPtr name, int length);
        void GetDisplayName(IntPtr name, int length);
        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetPath(IntPtr path, int length);
        void GetDSPath(uint section, IntPtr path, int length);
        void GetFileSysPath(uint section, IntPtr path, int length);
        void GetRegistryKey(uint section, out IntPtr key);
    }
    public static class LocalMachinePolicy {
        public static void ApplyDword(string subKey, string name, int value, bool deleteValue) {
            if (String.IsNullOrWhiteSpace(subKey) || !subKey.StartsWith("SOFTWARE\\Policies\\", StringComparison.OrdinalIgnoreCase) || subKey.Contains("..") || subKey.IndexOf('\0') >= 0)
                throw new ArgumentException("Local machine policy requires a SOFTWARE\\Policies subkey.");
            if (String.IsNullOrWhiteSpace(name) || name.IndexOf('\0') >= 0)
                throw new ArgumentException("Invalid policy value name.");
            Exception failure = null;
            Thread worker = new Thread(delegate() {
                ILocalGroupPolicyObject policy = null;
                try {
                    Type gpoType = Type.GetTypeFromCLSID(new Guid("EA502722-A23D-11D1-A7D3-0000F87571E3"), true);
                    policy = (ILocalGroupPolicyObject)Activator.CreateInstance(gpoType);
                    policy.OpenLocalMachineGPO(1);
                    IntPtr handle;
                    policy.GetRegistryKey(2, out handle);
                    using (SafeRegistryHandle safeHandle = new SafeRegistryHandle(handle, true))
                    using (RegistryKey root = RegistryKey.FromHandle(safeHandle)) {
                        if (deleteValue) {
                            using (RegistryKey key = root.OpenSubKey(subKey, true)) {
                                if (key != null) key.DeleteValue(name, false);
                            }
                        } else {
                            using (RegistryKey key = root.CreateSubKey(subKey)) {
                                if (key == null) throw new System.IO.IOException("Failed to create local GPO registry subkey.");
                                key.SetValue(name, value, RegistryValueKind.DWord);
                            }
                        }
                    }
                    Guid regExt = new Guid("35378EAC-683F-11D2-A89A-00C04FBBCFA2");
                    Guid editor = new Guid("EA502722-A23D-11D1-A7D3-0000F87571E3");
                    policy.Save(true, true, ref regExt, ref editor);
                } catch (Exception ex) { failure = ex; }
                finally {
                    try { if (policy != null) Marshal.FinalReleaseComObject(policy); } catch { }
                }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            worker.Join();
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}

// --- 3. LiveHookNative (Win32Foreground, PowerModeNative, ModuleNative, ProcessEnvNative) ---
namespace ZeroHook {
    public static class Win32Foreground {
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);
        public static int GetForegroundPid() {
            int pid = 0;
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return 0;
            uint tid = GetWindowThreadProcessId(hwnd, out pid);
            return tid != 0 ? pid : 0;
        }
    }

    public static class DwmNative {
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
        public static int EnableDarkTitleBar(IntPtr hwnd) {
            if (hwnd == IntPtr.Zero) return -1;
            int on = 1;
            int hr = DwmSetWindowAttribute(hwnd, 20, ref on, 4);
            if (hr != 0) hr = DwmSetWindowAttribute(hwnd, 19, ref on, 4);
            // Windows 11 22H2+: match title bar to true OLED black (#000000) and frame to #2D2D3A (COLORREF 0x00BBGGRR)
            int caption = 0x00000000;
            DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
            int border = 0x003A2D2D;
            DwmSetWindowAttribute(hwnd, 34, ref border, 4);
            return hr;
        }
    }

    public static class PowerModeNative {
        public delegate void ModeCallback(int mode, IntPtr context);
        [DllImport("powrprof.dll")] private static extern int PowerRegisterForEffectivePowerModeNotifications(uint version, ModeCallback callback, IntPtr context, out IntPtr handle);
        [DllImport("powrprof.dll")] private static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr handle);
        // Kept in a static field so the callback isn't collected while Windows still calls it
        private static readonly object sync = new object();
        private static readonly ModeCallback Keep = OnModeChanged;
        private static volatile int mode = -1;
        private static IntPtr handle = IntPtr.Zero;
        private static void OnModeChanged(int newMode, IntPtr context) { mode = newMode; }
        // -1 until Windows has reported once
        public static int Mode { get { return mode; } }
        public static int Start() {
            lock (sync) {
                if (handle != IntPtr.Zero) return 0;
                // 2 = EFFECTIVE_POWER_MODE_V2, the version that also reports Game Mode
                IntPtr h = IntPtr.Zero;
                int hr = PowerRegisterForEffectivePowerModeNotifications(2, Keep, IntPtr.Zero, out h);
                if (hr == 0) handle = h;
                return hr;
            }
        }
        public static void Stop() {
            lock (sync) {
                if (handle != IntPtr.Zero) {
                    PowerUnregisterFromEffectivePowerModeNotifications(handle);
                    handle = IntPtr.Zero;
                }
                mode = -1;
            }
        }
    }

    public class ModuleEntry {
        public string Name;
        public string Path;
    }

    public sealed class ProcessRuntimeHealth {
        public bool ProcessReadable;
        public uint PriorityClass;
        public string PriorityName;
        public bool EcoQoS;
        public bool TimerReadable;
        public double TimerResMs;
        public double TimerMinMs;
        public double TimerMaxMs;
    }

    public static class ModuleNative {
        const uint TH32CS_SNAPMODULE = 0x00000008;
        const uint TH32CS_SNAPMODULE32 = 0x00000010;
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint PROCESS_VM_READ = 0x0010;
        const uint LIST_MODULES_ALL = 0x03;
        const int ERROR_BAD_LENGTH = 24;
        const int ERROR_PARTIAL_COPY = 299;
        static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        static volatile Dictionary<string, string> driveMap;
        static readonly string cachedSystemRoot = (Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows").TrimEnd('\\');

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MODULEENTRY32W {
            public uint dwSize;
            public uint th32ModuleID;
            public uint th32ProcessID;
            public uint GlblcntUsage;
            public uint ProccntUsage;
            public IntPtr modBaseAddr;
            public uint modBaseSize;
            public IntPtr hModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool Module32FirstW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool Module32NextW(IntPtr hSnapshot, ref MODULEENTRY32W lpme);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool IsWow64Process(IntPtr hProcess, out bool wow64Process);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint QueryDosDeviceW(string lpDeviceName, StringBuilder lpTargetPath, uint ucchMax);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern uint GetPriorityClass(IntPtr hProcess);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetProcessInformation(IntPtr hProcess, int ProcessInformationClass, ref PROCESS_POWER_THROTTLING_STATE ProcessInformation, uint ProcessInformationSize);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool K32EnumProcessModulesEx(IntPtr hProcess, [Out] IntPtr[] lphModule, uint cb, out uint lpcbNeeded, uint dwFilterFlag);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint K32GetModuleFileNameExW(IntPtr hProcess, IntPtr hModule, StringBuilder lpFilename, uint nSize);
        [DllImport("ntdll.dll")]
        static extern int NtQueryTimerResolution(out uint max, out uint min, out uint cur);

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_POWER_THROTTLING_STATE {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        public static ProcessRuntimeHealth GetProcessRuntimeHealth(int pid) {
            ProcessRuntimeHealth res = new ProcessRuntimeHealth();
            res.PriorityName = "Unknown";
            try {
                uint tMax, tMin, tCur;
                if (NtQueryTimerResolution(out tMax, out tMin, out tCur) == 0 && tCur > 0) {
                    res.TimerReadable = true;
                    res.TimerResMs = tCur / 10000.0;
                    res.TimerMinMs = tMin / 10000.0;
                    res.TimerMaxMs = tMax / 10000.0;
                }
            } catch { }
            if (pid <= 0) return res;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
            if (h == IntPtr.Zero) return res;
            try {
                uint prio = GetPriorityClass(h);
                if (prio != 0) {
                    res.ProcessReadable = true;
                    res.PriorityClass = prio;
                    switch (prio) {
                        case 0x00000040: res.PriorityName = "Idle"; break;
                        case 0x00004000: res.PriorityName = "BelowNormal"; break;
                        case 0x00000020: res.PriorityName = "Normal"; break;
                        case 0x00008000: res.PriorityName = "AboveNormal"; break;
                        case 0x00000080: res.PriorityName = "High"; break;
                        case 0x00000100: res.PriorityName = "Realtime"; break;
                        default: res.PriorityName = "0x" + prio.ToString("X"); break;
                    }
                }
                try {
                    PROCESS_POWER_THROTTLING_STATE pts = new PROCESS_POWER_THROTTLING_STATE();
                    pts.Version = 1;
                    if (GetProcessInformation(h, 4, ref pts, (uint)Marshal.SizeOf(typeof(PROCESS_POWER_THROTTLING_STATE)))) {
                        res.ProcessReadable = true;
                        res.EcoQoS = ((pts.ControlMask & 1u) != 0) && ((pts.StateMask & 1u) != 0);
                    }
                } catch { }
            } finally {
                CloseHandle(h);
            }
            return res;
        }

        static List<ModuleEntry> GetModulesViaEnumEx(int pid) {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, (uint)pid);
            if (h == IntPtr.Zero) return null;
            try {
                uint needed = 0;
                IntPtr[] mods = new IntPtr[256];
                for (int attempt = 0; attempt < 4; attempt++) {
                    if (K32EnumProcessModulesEx(h, mods, (uint)(mods.Length * IntPtr.Size), out needed, LIST_MODULES_ALL)) {
                        int count = (int)(needed / (uint)IntPtr.Size);
                        if (count <= mods.Length) {
                            List<ModuleEntry> list = new List<ModuleEntry>(count);
                            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            StringBuilder sb = new StringBuilder(1024);
                            for (int i = 0; i < count; i++) {
                                sb.Clear();
                                uint n = K32GetModuleFileNameExW(h, mods[i], sb, (uint)sb.Capacity);
                                if (n == 0) continue;
                                string path = sb.ToString();
                                if (seen.Add(path)) {
                                    ModuleEntry m = new ModuleEntry();
                                    m.Path = path;
                                    int sl = path.LastIndexOf('\\');
                                    m.Name = (sl >= 0 && sl + 1 < path.Length) ? path.Substring(sl + 1) : path;
                                    list.Add(m);
                                }
                            }
                            return list.Count > 0 ? list : null;
                        }
                        if (count > 8192) count = 8192;
                        mods = new IntPtr[count + 64];
                        continue;
                    }
                    int e = Marshal.GetLastWin32Error();
                    if (e != ERROR_PARTIAL_COPY && e != ERROR_BAD_LENGTH) return null;
                    System.Threading.Thread.Sleep(25);
                }
                return null;
            } finally {
                CloseHandle(h);
            }
        }

        public static List<ModuleEntry> GetModules(int pid) {
            if (pid <= 0) throw new ArgumentOutOfRangeException("pid");
            IntPtr snap = INVALID_HANDLE_VALUE;
            int err = 0;
            // ERROR_BAD_LENGTH (24) / ERROR_PARTIAL_COPY (299): module list or WOW64 loader is changing; retry
            for (int i = 0; i < 8; i++) {
                snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)pid);
                if (snap != INVALID_HANDLE_VALUE) break;
                err = Marshal.GetLastWin32Error();
                if (err != ERROR_BAD_LENGTH && err != ERROR_PARTIAL_COPY) break;
                System.Threading.Thread.Sleep(25);
            }
            if (snap == INVALID_HANDLE_VALUE) {
                if (err == ERROR_BAD_LENGTH || err == ERROR_PARTIAL_COPY) {
                    List<ModuleEntry> exList = GetModulesViaEnumEx(pid);
                    if (exList != null && exList.Count > 0) return exList;
                }
                throw new Win32Exception(err);
            }

            List<ModuleEntry> list = new List<ModuleEntry>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try {
                MODULEENTRY32W entry = new MODULEENTRY32W();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
                if (!Module32FirstW(snap, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
                do {
                    string path = entry.szExePath ?? "";
                    string key = path.Length > 0 ? path : (entry.szModule ?? "");
                    if (seen.Add(key)) {
                        ModuleEntry m = new ModuleEntry();
                        m.Name = entry.szModule ?? "";
                        m.Path = path;
                        list.Add(m);
                    }
                } while (Module32NextW(snap, ref entry));
            } finally {
                CloseHandle(snap);
            }
            return list;
        }

        // 32 = 32-bit process on 64-bit Windows, 64 = 64-bit process, 0 = could not tell
        public static int GetBitness(int pid) {
            if (pid <= 0) return 0;
            if (!Environment.Is64BitOperatingSystem) return 32;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
            if (h == IntPtr.Zero) return 0;
            try {
                bool wow64;
                if (!IsWow64Process(h, out wow64)) return 0;
                return wow64 ? 32 : 64;
            } finally {
                CloseHandle(h);
            }
        }

        public static void RefreshDriveMap() {
            Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            StringBuilder sb = new StringBuilder(1024);
            foreach (string drive in Environment.GetLogicalDrives()) {
                string letter = drive.Substring(0, 2);
                sb.Clear();
                if (QueryDosDeviceW(letter, sb, (uint)sb.Capacity) > 0) {
                    string dev = sb.ToString();
                    if (!dev.EndsWith(@"\", StringComparison.Ordinal)) dev += @"\";
                    map[dev] = letter + @"\";
                }
            }
            driveMap = map;
        }

        // Kernel events report \Device\HarddiskVolume3\... paths; turn them into C:\... paths
        public static string DevicePathToDosPath(string devicePath) {
            if (string.IsNullOrEmpty(devicePath)) return devicePath;
            if (devicePath.StartsWith(@"\??\", StringComparison.Ordinal)) {
                devicePath = devicePath.Substring(4);
            }
            if (devicePath.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) {
                return cachedSystemRoot + devicePath.Substring(11);
            }
            if (!devicePath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return devicePath;
            Dictionary<string, string> map = driveMap;
            if (map == null) { RefreshDriveMap(); map = driveMap; }
            if (map == null) return devicePath;
            foreach (KeyValuePair<string, string> kv in map) {
                if (devicePath.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase)) {
                    return kv.Value + devicePath.Substring(kv.Key.Length);
                }
            }
            return devicePath;
        }
    }

    public static class ProcessEnvNative {
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint PROCESS_VM_READ = 0x0010;
        const int ProcessBasicInformation = 0;
        const int ProcessWow64Information = 26;
        const long MaxEnvBytes = 4L * 1024 * 1024;

        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_BASIC_INFORMATION {
            public IntPtr ExitStatus;
            public IntPtr PebBaseAddress;
            public IntPtr AffinityMask;
            public IntPtr BasePriority;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr hProcess, int infoClass, ref PROCESS_BASIC_INFORMATION info, int length, out int returnLength);
        [DllImport("ntdll.dll")]
        static extern int NtQueryInformationProcess(IntPtr hProcess, int infoClass, out IntPtr info, int length, out int returnLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, [Out] byte[] lpBuffer, IntPtr nSize, out IntPtr lpNumberOfBytesRead);

        static byte[] Read(IntPtr h, long address, int size) {
            if (address == 0 || size <= 0) return null;
            byte[] buffer = new byte[size];
            IntPtr read;
            if (!ReadProcessMemory(h, new IntPtr(address), buffer, new IntPtr(size), out read)) return null;
            return read.ToInt64() == size ? buffer : null;
        }

        static long ReadPointer(IntPtr h, long address, bool is32) {
            byte[] b = Read(h, address, is32 ? 4 : 8);
            if (b == null) return 0;
            return is32 ? (long)BitConverter.ToUInt32(b, 0) : BitConverter.ToInt64(b, 0);
        }

        static byte[] ReadPartial(IntPtr h, long address, int size, out int gotBytes) {
            gotBytes = 0;
            if (address == 0 || size <= 0) return null;
            byte[] buffer = new byte[size];
            IntPtr read;
            bool ok = ReadProcessMemory(h, new IntPtr(address), buffer, new IntPtr(size), out read);
            long got = read.ToInt64();
            if (!ok && got <= 0) return null;
            if (got <= 0 || got > size) return null;
            gotBytes = (int)got;
            return buffer;
        }

        // "NAME=value" strings, or null when the process cannot be opened or read
        public static string[] GetEnvironment(int pid) {
            if (pid <= 0 || IntPtr.Size != 8) return null;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, false, (uint)pid);
            if (h == IntPtr.Zero) return null;
            try {
                int returnLength;
                IntPtr peb32;
                bool is32 = false;
                long peb;
                if (NtQueryInformationProcess(h, ProcessWow64Information, out peb32, IntPtr.Size, out returnLength) == 0 && peb32 != IntPtr.Zero) {
                    is32 = true;
                    peb = peb32.ToInt64();
                } else {
                    PROCESS_BASIC_INFORMATION pbi = new PROCESS_BASIC_INFORMATION();
                    if (NtQueryInformationProcess(h, ProcessBasicInformation, ref pbi, Marshal.SizeOf(typeof(PROCESS_BASIC_INFORMATION)), out returnLength) != 0) return null;
                    peb = pbi.PebBaseAddress.ToInt64();
                }
                // PEB.ProcessParameters, then RTL_USER_PROCESS_PARAMETERS.Environment and .EnvironmentSize (Windows 8 and later)
                long parameters = ReadPointer(h, peb + (is32 ? 0x10 : 0x20), is32);
                if (parameters == 0) return null;
                long env = ReadPointer(h, parameters + (is32 ? 0x48 : 0x80), is32);
                long size = ReadPointer(h, parameters + (is32 ? 0x290 : 0x3F0), is32);
                if (env == 0) return null;
                if (size <= 0 || size > MaxEnvBytes) size = 32 * 1024;
                int gotBytes = 0;
                byte[] block = ReadPartial(h, env, (int)size, out gotBytes);
                // If the size field was not usable, the read can run past the block: retry smaller
                while (block == null && size > 512) {
                    size /= 2;
                    block = ReadPartial(h, env, (int)size, out gotBytes);
                }
                if (block == null || gotBytes < 2) return null;
                int limit = gotBytes & ~1;
                List<string> vars = new List<string>();
                int pos = 0;
                while (pos < limit) {
                    int start = pos;
                    while (pos < limit && (block[pos] != 0 || block[pos + 1] != 0)) pos += 2;
                    if (pos == start) break; // empty NUL-terminated string ends the block
                    vars.Add(Encoding.Unicode.GetString(block, start, pos - start));
                    pos += 2;
                }
                return vars.ToArray();
            } finally {
                CloseHandle(h);
            }
        }
    }
}

// --- 4. TaskbarNative (AppUserModelID & Jump List) ---
namespace ZeroHook {
    public static class TaskbarNative {
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct PropertyKey {
            public Guid FormatId;
            public uint PropertyId;
        }

        // PROPVARIANT, used here only for a string (VT_LPWSTR) or nothing (VT_EMPTY)
        [StructLayout(LayoutKind.Sequential)]
        internal struct PropVariant {
            public ushort VarType;
            public ushort Reserved1;
            public ushort Reserved2;
            public ushort Reserved3;
            public IntPtr Value;
            public IntPtr Value2;
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IPropertyStore {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindContext, int flags, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);

        private static readonly Guid AppUserModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private const ushort VT_LPWSTR = 31;
        private const int GPS_DEFAULT = 0;
        private const int GPS_READWRITE = 2;

        private static PropertyKey Key(uint propertyId) {
            PropertyKey key = new PropertyKey();
            key.FormatId = AppUserModel;
            key.PropertyId = propertyId;
            return key;
        }

        private static void SetString(IPropertyStore store, uint propertyId, string value) {
            PropertyKey key = Key(propertyId);
            PropVariant pv = new PropVariant();
            if (!String.IsNullOrEmpty(value)) {
                pv.VarType = VT_LPWSTR;
                pv.Value = Marshal.StringToCoTaskMemUni(value);
            }
            try {
                Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref pv));
            } finally {
                PropVariantClear(ref pv);
            }
        }

        private static string GetString(IPropertyStore store, uint propertyId) {
            PropertyKey key = Key(propertyId);
            PropVariant pv;
            Marshal.ThrowExceptionForHR(store.GetValue(ref key, out pv));
            try {
                return (pv.VarType == VT_LPWSTR && pv.Value != IntPtr.Zero) ? Marshal.PtrToStringUni(pv.Value) : null;
            } finally {
                PropVariantClear(ref pv);
            }
        }

        private static IPropertyStore OpenFile(string path, int flags) {
            Guid iid = typeof(IPropertyStore).GUID;
            IPropertyStore store;
            Marshal.ThrowExceptionForHR(SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, flags, ref iid, out store));
            return store;
        }

        // A window's own taskbar identity, and what a button pinned from it starts. The ID goes first: Windows reads
        // the relaunch properties only on a window with an ID of its own, and the command only with its display name.
        public static void SetWindow(IntPtr hwnd, string appId, string command, string displayName, string iconResource) {
            Guid iid = typeof(IPropertyStore).GUID;
            IPropertyStore store;
            Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(hwnd, ref iid, out store));
            try {
                SetString(store, 5, appId);
                SetString(store, 3, iconResource);
                SetString(store, 2, command);
                SetString(store, 4, displayName);
                store.Commit();
            } finally {
                if (store != null) Marshal.ReleaseComObject(store);
            }
        }

        // A shortcut's AppUserModelID: the windows it opens share its taskbar button, and pinning one pins the shortcut
        public static void SetShortcutAppId(string path, string appId) {
            IPropertyStore store = OpenFile(path, GPS_READWRITE);
            try {
                SetString(store, 5, appId);
                Marshal.ThrowExceptionForHR(store.Commit());
            } finally {
                if (store != null) Marshal.ReleaseComObject(store);
            }
        }

        public static string GetShortcutAppId(string path) {
            IPropertyStore store = OpenFile(path, GPS_DEFAULT);
            try {
                return GetString(store, 5);
            } finally {
                if (store != null) Marshal.ReleaseComObject(store);
            }
        }

        // The Jump List Windows keeps for an AppUserModelID (ICustomDestinationList on CLSID_DestinationList). Only
        // DeleteList is called; the other methods are declared so that it has its place in the interface.
        [ComImport, Guid("6332DEBF-87B5-4670-90C0-5E57B408A49E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface ICustomDestinationList {
            [PreserveSig] int SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
            [PreserveSig] int BeginList(out uint minSlots, ref Guid riid, out IntPtr list);
            [PreserveSig] int AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, IntPtr items);
            [PreserveSig] int AppendKnownCategory(int category);
            [PreserveSig] int AddUserTasks(IntPtr items);
            [PreserveSig] int CommitList();
            [PreserveSig] int GetRemovedDestinations(ref Guid riid, out IntPtr items);
            [PreserveSig] int DeleteList([MarshalAs(UnmanagedType.LPWStr)] string appId);
            [PreserveSig] int AbortList();
        }

        [ComImport, Guid("77F10CF0-3DB5-4966-B520-B7C54FD35ED6"), ClassInterface(ClassInterfaceType.None)]
        internal class DestinationList { }

        // Removes the tasks and categories a program put in the Jump List of an AppUserModelID. Returns the HRESULT.
        public static int DeleteJumpList(string appId) {
            ICustomDestinationList list = (ICustomDestinationList)new DestinationList();
            try {
                return list.DeleteList(appId);
            } finally {
                if (list != null) Marshal.ReleaseComObject(list);
            }
        }
    }
}

// --- 5. DisplayRefreshNative (Display Hz, HAGS D3DKMT, PCI ReBAR, NVAPI/ADLX VRR) ---
namespace ZeroHook
{
    public sealed class DisplayModeInfo
    {
        public string DeviceName;
        public string MonitorName;
        public string AdapterName;
        public bool IsPrimary;
        public int Width;
        public int Height;
        public int CurrentHz;
        public int MaxHzAtRes;
        public int PreferredWidth;
        public int PreferredHeight;
        public int PreferredHz;
    }

    public sealed class GpuHagsInfo
    {
        public string AdapterName;
        public bool IsSoftware;
        public bool HwSchSupported;
        public bool HwSchEnabled;
        public bool HwSchEnabledByDefault;
    }

    public sealed class PciGpuBarInfo
    {
        public string Name;
        public string PnpDeviceId;
        public string PdoName;
        public double MaxBarMb;
        public bool ResourceFound;
        public uint CurrentLinkSpeed;
        public uint CurrentLinkWidth;
        public uint MaxLinkSpeed;
        public uint MaxLinkWidth;
    }

    public sealed class PciIntSupportInfo
    {
        public string PnpDeviceId;
        public uint SupportMask;
        public uint MaxMessages;
    }

    public sealed class CpuCoreTopoInfo
    {
        public int CoreIndex;
        public int PrimaryCpu;
        public int[] LogicalIds;
        public int[] SmtSiblings;
        public byte EfficiencyClass;
        public bool IsPCore;
        public int CcdIndex;
        public int L3CacheMB;
        public int SchedulingClass;
        public bool IsPreferredCore;
    }

    public sealed class CpuTopologyInfo
    {
        public bool Ok;
        public int ActiveGroupCount;
        public int PhysicalCoreCount;
        public int LogicalCpuCount;
        public int Group0LogicalCount;
        public ulong Group0Mask;
        public bool IsHybrid;
        public bool IsMultiCcd;
        public bool HasAsymmetricL3;
        public int CcdCount;
        public int PrimaryCcdIndex;
        public bool HasSchedulingClass;
        public int MaxSchedulingClass;
        public CpuCoreTopoInfo[] Cores;
    }

    public sealed class UsbControllerPeripheralInfo
    {
        public string PciPnpId;
        public bool HasMouse;
        public bool HasWiredMouse;
        public bool HasKeyboard;
        public bool HasController;
        public bool HasWiredController;
        public bool HasAudio;
        public bool HasCamera;
        public bool HasDisk;
        public bool HasNetwork;
        public bool HasCapture;
        public bool SharedWithHighBandwidth;
        public string[] MouseNames;
        public string[] ControllerNames;
        public string[] DeviceLabels;
        public string SummaryText;
    }

    // One wired or Bluetooth mouse / controller and the way it is plugged in (PC Health Check)
    public sealed class UsbInputPathInfo
    {
        public string Tag;                      // "Mouse" or "Controller"
        public string Name;
        public bool IsBluetooth;
        public bool IsKeyboard;                 // a keyboard's extra mouse interface (mouse keys, macros), not a real mouse
        public int HubCount;                    // USB hubs between the device and its controller's root hub
        public string PciPnpId;                 // the USB host controller it ends up on
        public string ControllerName;
        public string ControllerService;
        public string ControllerCompatibleIds;  // ';'-joined
    }

    public sealed class PciUsbPathInfo
    {
        public string PnpDeviceId;
        public int BusNumber;
        public int PciDevice;
        public int PciFunction;
        public int PciHopCount;
        public string RootPortPnpId;
        public int RootPortBus;
        public int RootPortDevice;
        public int RootPortFunction;
        public string[] AncestorIds;
    }

    public sealed class CoreParkingAcInfo
    {
        public bool Ok;
        public string SchemeGuid;
        public int MinCoresAc;
        public int MinCores1Ac;
    }

    public sealed class PciNvmeLinkInfo
    {
        public string Name;
        public string ControllerName;
        public string ServiceName;
        public string PnpDeviceId;
        public uint CurrentLinkSpeed;
        public uint CurrentLinkWidth;
        public uint MaxLinkSpeed;
        public uint MaxLinkWidth;
    }

    public sealed class GpuVrrInfo
    {
        public bool Detected;
        public string Vendor;
        public string TechName;
        public bool MonitorSupportsVrr;
        public bool ActiveOnPrimary;
        public int NvVrrMode;
        public bool IsTrueGsync;
    }

    public sealed class ProblemDeviceInfo
    {
        public string Name;
        public string DeviceID;
        public int ConfigManagerErrorCode;
        public string Service;
        public string PNPClass;
    }

    public sealed class PciInterruptSnapshot
    {
        public string[] PresentIds;
        public string[] ProblemIds;
        public PciIntSupportInfo[] Support;
        public PciUsbPathInfo[] UsbPaths;
    }

    public sealed class HidDeviceInfo
    {
        public string Name;
        public string DeviceID;
        public string[] HardwareID;
        public string[] CompatibleID;
    }

    public static class DisplayRefreshNative
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public D3DKMT_LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public D3DKMT_LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_MODE_INFO
        {
            public uint infoType;
            public uint id;
            public D3DKMT_LUID adapterId;
            public ulong u0, u1, u2, u3, u4, u5;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public uint type;
            public uint size;
            public D3DKMT_LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_VIDEO_SIGNAL_INFO
        {
            public ulong pixelRate;
            public DISPLAYCONFIG_RATIONAL hSyncFreq;
            public DISPLAYCONFIG_RATIONAL vSyncFreq;
            public uint activeWidth;
            public uint activeHeight;
            public uint totalWidth;
            public uint totalHeight;
            public uint videoStandard;
            public uint scanLineOrdering;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_TARGET_PREFERRED_MODE
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint width;
            public uint height;
            public DISPLAYCONFIG_VIDEO_SIGNAL_INFO targetVideoSignalInfo;
        }

        [DllImport("user32.dll")]
        static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll")]
        static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_PREFERRED_MODE requestPacket);

        static Dictionary<string, List<int[]>> GetPreferredModesByDevice()
        {
            var map = new Dictionary<string, List<int[]>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                const uint QDC_ONLY_ACTIVE_PATHS = 2;
                const int ERROR_INSUFFICIENT_BUFFER = 122;
                DISPLAYCONFIG_PATH_INFO[] paths = null;
                uint np = 0, nm = 0;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out np, out nm) != 0 || np == 0) return map;
                    paths = new DISPLAYCONFIG_PATH_INFO[np];
                    var modes = new DISPLAYCONFIG_MODE_INFO[nm];
                    int rc = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero);
                    if (rc == 0) break;
                    paths = null;
                    if (rc != ERROR_INSUFFICIENT_BUFFER) return map;
                }
                if (paths == null) return map;
                uint srcSize = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                uint prefSize = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_TARGET_PREFERRED_MODE));
                for (uint i = 0; i < np; i++)
                {
                    var src = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    src.header.type = 1; // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
                    src.header.size = srcSize;
                    src.header.adapterId = paths[i].sourceInfo.adapterId;
                    src.header.id = paths[i].sourceInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref src) != 0 || string.IsNullOrEmpty(src.viewGdiDeviceName)) continue;

                    var pref = new DISPLAYCONFIG_TARGET_PREFERRED_MODE();
                    pref.header.type = 3; // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_PREFERRED_MODE
                    pref.header.size = prefSize;
                    pref.header.adapterId = paths[i].targetInfo.adapterId;
                    pref.header.id = paths[i].targetInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref pref) != 0) continue;
                    if (pref.width == 0 || pref.height == 0 || pref.targetVideoSignalInfo.vSyncFreq.Denominator == 0) continue;

                    double hz = (double)pref.targetVideoSignalInfo.vSyncFreq.Numerator / pref.targetVideoSignalInfo.vSyncFreq.Denominator;
                    int prefHz = (int)Math.Round(hz);
                    if (prefHz < 20 || prefHz > 1000) continue;

                    List<int[]> entries;
                    if (!map.TryGetValue(src.viewGdiDeviceName, out entries))
                    {
                        entries = new List<int[]>();
                        map[src.viewGdiDeviceName] = entries;
                    }
                    entries.Add(new int[] { (int)pref.width, (int)pref.height, prefHz });
                }
            }
            catch { }
            return map;
        }

        public static DisplayModeInfo[] GetDisplays()
        {
            List<DisplayModeInfo> list = new List<DisplayModeInfo>();
            Dictionary<string, List<int[]>> prefMap = GetPreferredModesByDevice();
            for (uint i = 0; i < 32; i++)
            {
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf(dd);
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if ((dd.StateFlags & 0x1) == 0) continue; // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP
                DEVMODE cur = new DEVMODE();
                cur.dmSize = (short)Marshal.SizeOf(cur);
                if (!EnumDisplaySettings(dd.DeviceName, -1, ref cur)) continue; // ENUM_CURRENT_SETTINGS
                int maxHz = cur.dmDisplayFrequency;
                DEVMODE mode = new DEVMODE();
                mode.dmSize = (short)Marshal.SizeOf(mode);
                for (int m = 0; m < 4096; m++)
                {
                    if (!EnumDisplaySettings(dd.DeviceName, m, ref mode)) break;
                    if (mode.dmPelsWidth == cur.dmPelsWidth && mode.dmPelsHeight == cur.dmPelsHeight &&
                        (mode.dmDisplayFlags & 2) == (cur.dmDisplayFlags & 2) &&
                        (cur.dmBitsPerPel <= 0 || mode.dmBitsPerPel == cur.dmBitsPerPel) &&
                        mode.dmDisplayFrequency > maxHz)
                        maxHz = mode.dmDisplayFrequency;
                }
                string monName = dd.DeviceString;
                string fallbackMon = null;
                for (uint j = 0; j < 16; j++)
                {
                    DISPLAY_DEVICE mon = new DISPLAY_DEVICE();
                    mon.cb = Marshal.SizeOf(mon);
                    if (!EnumDisplayDevices(dd.DeviceName, j, ref mon, 0)) break;
                    if (string.IsNullOrEmpty(mon.DeviceString)) continue;
                    if (fallbackMon == null) fallbackMon = mon.DeviceString;
                    if ((mon.StateFlags & 0x1) != 0) { monName = mon.DeviceString; fallbackMon = null; break; }
                }
                if (fallbackMon != null) monName = fallbackMon;
                DisplayModeInfo info = new DisplayModeInfo();
                info.DeviceName = dd.DeviceName;
                info.MonitorName = monName;
                info.AdapterName = dd.DeviceString;
                info.IsPrimary = (dd.StateFlags & 0x4) != 0;
                info.Width = cur.dmPelsWidth;
                info.Height = cur.dmPelsHeight;
                info.CurrentHz = cur.dmDisplayFrequency;
                info.MaxHzAtRes = maxHz;
                bool rot90 = ((cur.dmFields & 0x80) != 0) && (cur.dmDisplayOrientation == 1 || cur.dmDisplayOrientation == 3);
                List<int[]> prefEntries;
                if (prefMap.TryGetValue(dd.DeviceName, out prefEntries) && prefEntries.Count > 0)
                {
                    int[] best = null;
                    foreach (int[] e in prefEntries)
                    {
                        int ew = rot90 ? e[1] : e[0];
                        int eh = rot90 ? e[0] : e[1];
                        if (ew == cur.dmPelsWidth && eh == cur.dmPelsHeight)
                        {
                            if (best == null || e[2] > best[2]) best = e;
                        }
                    }
                    if (best == null) best = prefEntries[0];
                    info.PreferredWidth = rot90 ? best[1] : best[0];
                    info.PreferredHeight = rot90 ? best[0] : best[1];
                    info.PreferredHz = best[2];
                }
                list.Add(info);
            }
            return list.ToArray();
        }

        // --- Live HAGS status via D3DKMT (dxgkrnl.sys KMTQAITYPE_WDDM_2_7_CAPS) ---
        [StructLayout(LayoutKind.Sequential)]
        struct D3DKMT_LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct D3DKMT_ADAPTERINFO
        {
            public uint hAdapter;
            public D3DKMT_LUID AdapterLuid;
            public uint NumOfSources;
            public int bPresentMoveRegionsPreferred;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct D3DKMT_ENUMADAPTERS2
        {
            public uint NumAdapters;
            public IntPtr pAdapters;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct D3DKMT_QUERYADAPTERINFO
        {
            public uint hAdapter;
            public uint Type;
            public IntPtr pPrivateDriverData;
            public uint PrivateDriverDataSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct D3DKMT_CLOSEADAPTER { public uint hAdapter; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct D3DKMT_ADAPTERREGISTRYINFO
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string AdapterString;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string BiosString;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DacType;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ChipType;
        }

        [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 arg);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO arg);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER arg);

        public static GpuHagsInfo[] GetGpuHags()
        {
            List<GpuHagsInfo> list = new List<GpuHagsInfo>();
            D3DKMT_ENUMADAPTERS2 ea = new D3DKMT_ENUMADAPTERS2();
            if (D3DKMTEnumAdapters2(ref ea) != 0 || ea.NumAdapters == 0) return list.ToArray();
            if (ea.NumAdapters > 128) ea.NumAdapters = 128;
            uint allocAdapters = ea.NumAdapters;
            int sz = Marshal.SizeOf(typeof(D3DKMT_ADAPTERINFO));
            ea.pAdapters = Marshal.AllocHGlobal(sz * (int)allocAdapters);
            try
            {
                if (D3DKMTEnumAdapters2(ref ea) != 0) return list.ToArray();
                uint count = ea.NumAdapters <= allocAdapters ? ea.NumAdapters : allocAdapters;
                int regSz = Marshal.SizeOf(typeof(D3DKMT_ADAPTERREGISTRYINFO));
                byte[] zeroReg = new byte[regSz];
                IntPtr p4 = IntPtr.Zero;
                IntPtr pReg = IntPtr.Zero;
                uint closedCount = 0;
                try
                {
                    p4 = Marshal.AllocHGlobal(4);
                    pReg = Marshal.AllocHGlobal(regSz);
                    for (uint i = 0; i < count; i++)
                    {
                        D3DKMT_ADAPTERINFO ai = (D3DKMT_ADAPTERINFO)Marshal.PtrToStructure(IntPtr.Add(ea.pAdapters, (int)i * sz), typeof(D3DKMT_ADAPTERINFO));
                        try
                        {
                            Marshal.WriteInt32(p4, 0);
                            D3DKMT_QUERYADAPTERINFO qType = new D3DKMT_QUERYADAPTERINFO { hAdapter = ai.hAdapter, Type = 15, pPrivateDriverData = p4, PrivateDriverDataSize = 4 };
                            bool isSw = false;
                            if (D3DKMTQueryAdapterInfo(ref qType) == 0)
                            {
                                uint aType = (uint)Marshal.ReadInt32(p4);
                                isSw = (aType & 4u) != 0; // SoftwareDevice
                            }

                            string name = "";
                            Marshal.Copy(zeroReg, 0, pReg, regSz);
                            D3DKMT_QUERYADAPTERINFO qReg = new D3DKMT_QUERYADAPTERINFO { hAdapter = ai.hAdapter, Type = 8, pPrivateDriverData = pReg, PrivateDriverDataSize = (uint)regSz };
                            if (D3DKMTQueryAdapterInfo(ref qReg) == 0)
                            {
                                D3DKMT_ADAPTERREGISTRYINFO ri = (D3DKMT_ADAPTERREGISTRYINFO)Marshal.PtrToStructure(pReg, typeof(D3DKMT_ADAPTERREGISTRYINFO));
                                name = ri.AdapterString ?? "";
                            }

                            Marshal.WriteInt32(p4, 0);
                            D3DKMT_QUERYADAPTERINFO q27 = new D3DKMT_QUERYADAPTERINFO { hAdapter = ai.hAdapter, Type = 70, pPrivateDriverData = p4, PrivateDriverDataSize = 4 };
                            if (D3DKMTQueryAdapterInfo(ref q27) == 0)
                            {
                                uint caps = (uint)Marshal.ReadInt32(p4);
                                GpuHagsInfo hi = new GpuHagsInfo();
                                hi.AdapterName = name.Trim();
                                hi.IsSoftware = isSw;
                                hi.HwSchSupported = (caps & 1u) != 0;
                                hi.HwSchEnabled = (caps & 2u) != 0;
                                hi.HwSchEnabledByDefault = (caps & 4u) != 0;
                                list.Add(hi);
                            }
                        }
                        finally
                        {
                            closedCount = i + 1;
                            D3DKMT_CLOSEADAPTER cl = new D3DKMT_CLOSEADAPTER { hAdapter = ai.hAdapter };
                            D3DKMTCloseAdapter(ref cl);
                        }
                    }
                }
                finally
                {
                    for (uint rem = closedCount; rem < count; rem++)
                    {
                        try
                        {
                            D3DKMT_ADAPTERINFO aiRem = (D3DKMT_ADAPTERINFO)Marshal.PtrToStructure(IntPtr.Add(ea.pAdapters, (int)rem * sz), typeof(D3DKMT_ADAPTERINFO));
                            D3DKMT_CLOSEADAPTER clRem = new D3DKMT_CLOSEADAPTER { hAdapter = aiRem.hAdapter };
                            D3DKMTCloseAdapter(ref clRem);
                        }
                        catch { }
                    }
                    if (p4 != IntPtr.Zero) Marshal.FreeHGlobal(p4);
                    if (pReg != IntPtr.Zero) Marshal.FreeHGlobal(pReg);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ea.pAdapters);
            }
            return list.ToArray();
        }

        // --- PCI GPU Memory BAR sizes via SetupAPI + kernel PnP ResourceMap (no WMI) ---
        static readonly Guid GUID_DEVCLASS_DISPLAY = new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
        static readonly UIntPtr HKEY_LOCAL_MACHINE = new UIntPtr(0x80000002u);

        [StructLayout(LayoutKind.Sequential)]
        struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        static readonly Guid GUID_PCI_DEVPROP = new Guid("3ab22e31-8264-4b4e-9af5-a8d2d8e33e62");
        static readonly Guid GUID_DEVCLASS_SCSIADAPTER = new Guid("4d36e97b-e325-11ce-bfc1-08002be10318");
        static readonly Guid GUID_DEVCLASS_USB = new Guid("36fc9e60-c465-11cf-8056-444553540000");
        static readonly Guid GUID_DEVCLASS_HIDCLASS = new Guid("745a17a0-74d3-11d0-b6fe-00a0c90f57da");

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Child(out uint child, uint devInst, uint flags);

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Sibling(out uint sibling, uint devInst, uint flags);

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Parent(out uint parent, uint devInst, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_Device_IDW(uint devInst, System.Text.StringBuilder buffer, int bufferLen, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint property, out uint regDataType, byte[] buffer, ref uint length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY propertyKey, out uint propertyType, byte[] propertyBuffer, ref uint propertyBufferSize, uint flags);

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetSystemCpuSetInformation(IntPtr information, uint bufferLength, out uint returnedLength, IntPtr process, uint flags);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll")]
        public static extern ulong GetTickCount64();

        [DllImport("powrprof.dll")]
        static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupOfPowerSettingsGuid, ref Guid powerSettingGuid, out uint acValueIndex);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevsW(ref Guid ClassGuid, string Enumerator, IntPtr hwndParent, uint Flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr SetupDiGetClassDevsW(IntPtr ClassGuid, string Enumerator, IntPtr hwndParent, uint Flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, uint Property, out uint PropertyRegDataType, byte[] PropertyBuffer, uint PropertyBufferSize, out uint RequiredSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDevicePropertyW(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, ref DEVPROPKEY PropertyKey, out uint PropertyType, byte[] PropertyBuffer, uint PropertyBufferSize, out uint RequiredSize, uint Flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SetupDiGetDeviceInstanceIdW(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, System.Text.StringBuilder DeviceInstanceId, uint DeviceInstanceIdSize, out uint RequiredSize);

        [DllImport("setupapi.dll", SetLastError = true)]
        static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        static uint GetPciDevUint32(IntPtr h, ref SP_DEVINFO_DATA d, uint pid)
        {
            DEVPROPKEY k = new DEVPROPKEY();
            k.fmtid = GUID_PCI_DEVPROP;
            k.pid = pid;
            uint pType = 0, req = 0;
            byte[] buf = new byte[16];
            if (SetupDiGetDevicePropertyW(h, ref d, ref k, out pType, buf, (uint)buf.Length, out req, 0) && req >= 4)
                return BitConverter.ToUInt32(buf, 0);
            return 0;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegOpenKeyExW(UIntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[] lpData, ref uint lpcbData);

        [DllImport("advapi32.dll")]
        static extern int RegCloseKey(IntPtr hKey);

        static string GetDevStrProp(IntPtr h, ref SP_DEVINFO_DATA d, uint prop)
        {
            uint dt = 0, req = 0;
            byte[] buf = new byte[1024];
            if (SetupDiGetDeviceRegistryPropertyW(h, ref d, prop, out dt, buf, (uint)buf.Length, out req) && req >= 2)
                return System.Text.Encoding.Unicode.GetString(buf, 0, ((int)Math.Min(req, (uint)buf.Length)) & ~1).TrimEnd('\0');
            if (req > (uint)buf.Length && req <= 65536u)
            {
                buf = new byte[req];
                if (SetupDiGetDeviceRegistryPropertyW(h, ref d, prop, out dt, buf, (uint)buf.Length, out req) && req >= 2)
                    return System.Text.Encoding.Unicode.GetString(buf, 0, ((int)Math.Min(req, (uint)buf.Length)) & ~1).TrimEnd('\0');
            }
            return "";
        }

        static string[] GetDevMultiStrProp(IntPtr h, ref SP_DEVINFO_DATA d, uint prop)
        {
            uint dt = 0, req = 0;
            byte[] buf = new byte[2048];
            bool ok = SetupDiGetDeviceRegistryPropertyW(h, ref d, prop, out dt, buf, (uint)buf.Length, out req);
            if (!ok && req > (uint)buf.Length && req <= 65536u)
            {
                buf = new byte[req];
                ok = SetupDiGetDeviceRegistryPropertyW(h, ref d, prop, out dt, buf, (uint)buf.Length, out req);
            }
            if (!ok || req < 2) return new string[0];
            string raw = System.Text.Encoding.Unicode.GetString(buf, 0, ((int)Math.Min(req, (uint)buf.Length)) & ~1);
            return raw.Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        // Fast native replacement for Win32_PnPEntity WHERE PNPClass = 'HIDClass' AND Present = TRUE (~2 ms vs 300-500 ms WMI).
        public static HidDeviceInfo[] GetPresentHidDevices()
        {
            List<HidDeviceInfo> list = new List<HidDeviceInfo>();
            Guid g = GUID_DEVCLASS_HIDCLASS;
            IntPtr h = SetupDiGetClassDevsW(ref g, null, IntPtr.Zero, 2); // DIGCF_PRESENT
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return list.ToArray();
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    sb.Clear();
                    uint req;
                    if (!SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) || sb.Length == 0) continue;
                    string friendly = GetDevStrProp(h, ref d, 12).Trim(); // SPDRP_FRIENDLYNAME
                    string desc = GetDevStrProp(h, ref d, 0).Trim();      // SPDRP_DEVICEDESC
                    HidDeviceInfo item = new HidDeviceInfo();
                    item.DeviceID = sb.ToString();
                    item.Name = !string.IsNullOrEmpty(friendly) ? friendly : desc;
                    item.HardwareID = GetDevMultiStrProp(h, ref d, 1);    // SPDRP_HARDWAREID
                    item.CompatibleID = GetDevMultiStrProp(h, ref d, 2);  // SPDRP_COMPATIBLEIDS
                    list.Add(item);
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(h);
            }
            return list.ToArray();
        }

        static byte[] ReadRegRawBytes(IntPtr hKey, string valName)
        {
            uint typ = 0, cb = 0;
            int rc = RegQueryValueExW(hKey, valName, IntPtr.Zero, out typ, null, ref cb);
            if (rc != 0 || cb == 0 || cb > 65536) return null;
            byte[] buf = new byte[cb];
            rc = RegQueryValueExW(hKey, valName, IntPtr.Zero, out typ, buf, ref cb);
            return (rc == 0) ? buf : null;
        }

        static double ParseMaxBarMb(byte[] raw)
        {
            if (raw == null || raw.Length < 32) return 0;
            uint fullCount = BitConverter.ToUInt32(raw, 0);
            int off = 4;
            int stride = Environment.Is64BitOperatingSystem ? 20 : 16; // CM_PARTIAL_RESOURCE_DESCRIPTOR (wdm.h pshpack4)
            double maxMb = 0;
            for (uint f = 0; f < fullCount && off + 16 <= raw.Length; f++)
            {
                uint pCount = BitConverter.ToUInt32(raw, off + 12);
                off += 16;
                for (uint p = 0; p < pCount && off + stride <= raw.Length; p++)
                {
                    byte rType = raw[off];
                    ushort flags = BitConverter.ToUInt16(raw, off + 2);
                    uint len32 = BitConverter.ToUInt32(raw, off + 12);
                    ulong lenBytes = len32;
                    if (rType == 7) // CmResourceTypeMemoryLarge
                    {
                        if ((flags & 0x0200) != 0) lenBytes = (ulong)len32 << 8;       // CM_RESOURCE_MEMORY_LARGE_40
                        else if ((flags & 0x0400) != 0) lenBytes = (ulong)len32 << 16; // CM_RESOURCE_MEMORY_LARGE_48
                        else if ((flags & 0x0800) != 0) lenBytes = (ulong)len32 << 32; // CM_RESOURCE_MEMORY_LARGE_64
                    }
                    if (rType == 3 || rType == 7)
                    {
                        double mb = lenBytes / (1024.0 * 1024.0);
                        if (mb > maxMb) maxMb = mb;
                    }
                    int step = stride;
                    if (rType == 5) // CmResourceTypeDeviceSpecific: trailing DataSize bytes
                    {
                        uint extra = BitConverter.ToUInt32(raw, off + 4);
                        if (extra <= (uint)(raw.Length - off - stride)) step += (int)extra;
                        else return maxMb;
                    }
                    off += step;
                }
            }
            return maxMb;
        }

        public static PciGpuBarInfo[] GetPciGpuBars()
        {
            List<PciGpuBarInfo> list = new List<PciGpuBarInfo>();
            Guid g = GUID_DEVCLASS_DISPLAY;
            IntPtr h = SetupDiGetClassDevsW(ref g, "PCI", IntPtr.Zero, 2); // DIGCF_PRESENT
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return list.ToArray();
            IntPtr hKey = IntPtr.Zero;
            try
            {
                if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, @"HARDWARE\RESOURCEMAP\PnP Manager\PnpManager", 0, 0x20019u, out hKey) != 0)
                    hKey = IntPtr.Zero;
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    uint dnStatus = 0, dnProblem = 0;
                    if (CM_Get_DevNode_Status(out dnStatus, out dnProblem, d.DevInst, 0) != 0 ||
                        (dnStatus & 0x00000008u) == 0 || (dnStatus & 0x00000400u) != 0) continue;
                    sb.Clear();
                    uint req;
                    string pnp = SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) ? sb.ToString() : "";
                    string desc = GetDevStrProp(h, ref d, 0); // SPDRP_DEVICEDESC
                    string pdo = GetDevStrProp(h, ref d, 14); // SPDRP_PHYSICAL_DEVICE_OBJECT_NAME
                    PciGpuBarInfo info = new PciGpuBarInfo();
                    info.Name = desc.Trim();
                    info.PnpDeviceId = pnp;
                    info.PdoName = pdo;
                    info.MaxBarMb = 0;
                    info.ResourceFound = false;
                    info.CurrentLinkSpeed = GetPciDevUint32(h, ref d, 9);
                    info.CurrentLinkWidth = GetPciDevUint32(h, ref d, 10);
                    info.MaxLinkSpeed = GetPciDevUint32(h, ref d, 11);
                    info.MaxLinkWidth = GetPciDevUint32(h, ref d, 12);
                    if (hKey != IntPtr.Zero && !string.IsNullOrEmpty(pdo))
                    {
                        byte[] raw = ReadRegRawBytes(hKey, pdo + ".Translated");
                        if (raw == null) raw = ReadRegRawBytes(hKey, pdo + ".Raw");
                        if (raw != null)
                        {
                            info.ResourceFound = true;
                            info.MaxBarMb = ParseMaxBarMb(raw);
                        }
                    }
                    list.Add(info);
                }
            }
            finally
            {
                if (hKey != IntPtr.Zero) RegCloseKey(hKey);
                SetupDiDestroyDeviceInfoList(h);
            }
            return list.ToArray();
        }

        public static string[] GetPresentPciIds()
        {
            return GetPresentPciIds(false);
        }

        public static string[] GetPresentPciIds(bool includeProblem)
        {
            List<string> list = new List<string>();
            IntPtr h = SetupDiGetClassDevsW(IntPtr.Zero, "PCI", IntPtr.Zero, 6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return list.ToArray();
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    if (!includeProblem)
                    {
                        uint st = 0, prob = 0;
                        if (CM_Get_DevNode_Status(out st, out prob, d.DevInst, 0) != 0 ||
                            (st & 0x00000008u) == 0 || (st & 0x00000400u) != 0) continue; // DN_STARTED && !DN_HAS_PROBLEM
                    }
                    sb.Clear();
                    uint req;
                    if (SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) && sb.Length > 0)
                        list.Add(sb.ToString());
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(h);
            }
            return list.ToArray();
        }

        // Single-pass PCI enumeration returning present healthy PCI IDs, present problem PCI IDs,
        // PCI interrupt support capabilities, and (optionally) USB host controller PCI paths.
        public static PciInterruptSnapshot GetPciInterruptSnapshot()
        {
            return GetPciInterruptSnapshot(true);
        }

        public static PciInterruptSnapshot GetPciInterruptSnapshot(bool includeUsbPaths)
        {
            PciInterruptSnapshot snap = new PciInterruptSnapshot();
            List<string> present = new List<string>();
            List<string> problem = new List<string>();
            List<PciIntSupportInfo> support = new List<PciIntSupportInfo>();
            List<PciUsbPathInfo> usbPaths = new List<PciUsbPathInfo>();
            IntPtr h = SetupDiGetClassDevsW(IntPtr.Zero, "PCI", IntPtr.Zero, 6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
            if (h != IntPtr.Zero && h != new IntPtr(-1))
            {
                try
                {
                    SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                    d.cbSize = (uint)Marshal.SizeOf(d);
                    System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                    for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                    {
                        uint st = 0, prob = 0;
                        bool isHealthy = (CM_Get_DevNode_Status(out st, out prob, d.DevInst, 0) == 0 &&
                                          (st & 0x00000008u) != 0 && (st & 0x00000400u) == 0);
                        uint mask = GetPciDevUint32(h, ref d, 14); // DEVPKEY_PciDevice_InterruptSupport
                        sb.Clear();
                        uint req;
                        if (!SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) || sb.Length == 0) continue;
                        string id = sb.ToString();
                        if (isHealthy) present.Add(id);
                        else problem.Add(id);
                        if (mask != 0)
                        {
                            PciIntSupportInfo item = new PciIntSupportInfo();
                            item.PnpDeviceId = id;
                            item.SupportMask = mask;
                            item.MaxMessages = GetPciDevUint32(h, ref d, 15); // DEVPKEY_PciDevice_InterruptMessageMaximum
                            support.Add(item);
                        }
                        if (includeUsbPaths && d.ClassGuid == GUID_DEVCLASS_USB)
                        {
                            usbPaths.Add(BuildPciUsbPathInfo(d.DevInst, id, sb));
                        }
                    }
                }
                finally
                {
                    SetupDiDestroyDeviceInfoList(h);
                }
            }
            snap.PresentIds = present.ToArray();
            snap.ProblemIds = problem.ToArray();
            snap.Support = support.ToArray();
            snap.UsbPaths = usbPaths.ToArray();
            return snap;
        }

        // Fast native replacement for Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0 (PCI and ACPI devices only).
        public static ProblemDeviceInfo[] GetProblemPciAcpiDevices()
        {
            List<ProblemDeviceInfo> list = new List<ProblemDeviceInfo>();
            string[] enums = new string[] { "PCI", "ACPI" };
            System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
            for (int ei = 0; ei < enums.Length; ei++)
            {
                IntPtr h = SetupDiGetClassDevsW(IntPtr.Zero, enums[ei], IntPtr.Zero, 6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
                if (h == IntPtr.Zero || h == new IntPtr(-1)) continue;
                try
                {
                    SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                    d.cbSize = (uint)Marshal.SizeOf(d);
                    for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                    {
                        uint st = 0, prob = 0;
                        if (CM_Get_DevNode_Status(out st, out prob, d.DevInst, 0) != 0) continue;
                        if ((st & 0x00000400u) == 0 || prob == 0) continue; // DN_HAS_PROBLEM
                        sb.Clear();
                        uint req;
                        string id = SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) ? sb.ToString() : "";
                        string friendly = GetDevStrProp(h, ref d, 12).Trim();
                        string desc = GetDevStrProp(h, ref d, 0).Trim();
                        string svc = GetDevStrProp(h, ref d, 4).Trim();
                        string pnpClass = GetDevStrProp(h, ref d, 7).Trim(); // SPDRP_CLASS
                        ProblemDeviceInfo item = new ProblemDeviceInfo();
                        item.Name = !string.IsNullOrEmpty(friendly) ? friendly : desc;
                        item.DeviceID = id;
                        item.ConfigManagerErrorCode = unchecked((int)prob);
                        item.Service = svc;
                        item.PNPClass = pnpClass;
                        list.Add(item);
                    }
                }
                finally
                {
                    SetupDiDestroyDeviceInfoList(h);
                }
            }
            return list.ToArray();
        }

        public static PciIntSupportInfo[] GetPciInterruptSupport()
        {
            List<PciIntSupportInfo> list = new List<PciIntSupportInfo>();
            IntPtr h = SetupDiGetClassDevsW(IntPtr.Zero, "PCI", IntPtr.Zero, 6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return list.ToArray();
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    uint mask = GetPciDevUint32(h, ref d, 14); // DEVPKEY_PciDevice_InterruptSupport
                    if (mask == 0) continue;
                    sb.Clear();
                    uint req;
                    if (SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) && sb.Length > 0)
                    {
                        PciIntSupportInfo item = new PciIntSupportInfo();
                        item.PnpDeviceId = sb.ToString();
                        item.SupportMask = mask;
                        item.MaxMessages = GetPciDevUint32(h, ref d, 15); // DEVPKEY_PciDevice_InterruptMessageMaximum
                        list.Add(item);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(h);
            }
            return list.ToArray();
        }

        public static PciNvmeLinkInfo[] GetPciNvmeLinks()
        {
            List<PciNvmeLinkInfo> list = new List<PciNvmeLinkInfo>();
            Guid g = GUID_DEVCLASS_SCSIADAPTER;
            IntPtr h = SetupDiGetClassDevsW(ref g, "PCI", IntPtr.Zero, 2); // DIGCF_PRESENT
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return list.ToArray();
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    uint dnStatus = 0, dnProblem = 0;
                    if (CM_Get_DevNode_Status(out dnStatus, out dnProblem, d.DevInst, 0) != 0 ||
                        (dnStatus & 0x00000008u) == 0 || (dnStatus & 0x00000400u) != 0) continue;
                    string desc = GetDevStrProp(h, ref d, 0).Trim(); // SPDRP_DEVICEDESC
                    string svc = GetDevStrProp(h, ref d, 4).Trim();  // SPDRP_SERVICE
                    bool isNvme = (svc.IndexOf("nvme", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                  (desc.IndexOf("NVM Express", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                  (desc.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!isNvme) continue;

                    uint curW = GetPciDevUint32(h, ref d, 10);
                    uint maxW = GetPciDevUint32(h, ref d, 12);
                    if (curW == 0 || maxW == 0) continue;

                    sb.Clear();
                    uint req;
                    string pnp = SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) ? sb.ToString() : "";

                    string model = "";
                    try
                    {
                        uint child;
                        if (CM_Get_Child(out child, d.DevInst, 0) == 0)
                        {
                            uint rt, len = 512;
                            byte[] buf = new byte[512];
                            if (CM_Get_DevNode_Registry_PropertyW(child, 0x0Du, out rt, buf, ref len, 0) == 0 && len >= 2)
                                model = System.Text.Encoding.Unicode.GetString(buf, 0, ((int)Math.Min(len, (uint)buf.Length)) & ~1).TrimEnd('\0').Trim();
                        }
                    }
                    catch { }

                    PciNvmeLinkInfo info = new PciNvmeLinkInfo();
                    info.Name = !string.IsNullOrEmpty(model) ? model : (!string.IsNullOrEmpty(desc) ? desc : "NVMe SSD");
                    info.ControllerName = desc;
                    info.ServiceName = svc;
                    info.PnpDeviceId = pnp;
                    info.CurrentLinkSpeed = GetPciDevUint32(h, ref d, 9);
                    info.CurrentLinkWidth = curW;
                    info.MaxLinkSpeed = GetPciDevUint32(h, ref d, 11);
                    info.MaxLinkWidth = maxW;
                    list.Add(info);
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(h);
            }
            return list.ToArray();
        }

        // --- CPU Topology (physical cores, SMT siblings, Intel P/E EfficiencyClass, AMD L3/CCD groups) ---
        static volatile CpuTopologyInfo _cachedCpuTopology;

        public static CpuTopologyInfo GetCpuTopology()
        {
            CpuTopologyInfo cached = _cachedCpuTopology;
            if (cached != null) return cached;
            CpuTopologyInfo topo = new CpuTopologyInfo();
            topo.Ok = false;
            topo.ActiveGroupCount = 1;
            topo.Cores = new CpuCoreTopoInfo[0];
            uint len = 0;
            GetLogicalProcessorInformationEx(0xFFFF, IntPtr.Zero, ref len);
            if (len == 0 || len > 16u * 1024u * 1024u) return topo;
            uint allocLen = len;
            IntPtr buf = Marshal.AllocHGlobal((int)allocLen);
            try
            {
                if (!GetLogicalProcessorInformationEx(0xFFFF, buf, ref len)) return topo;
                uint usedLen = len <= allocLen ? len : allocLen;
                List<ulong> l3Masks = new List<ulong>();
                List<int> l3SizesMb = new List<int>();
                List<CpuCoreTopoInfo> coreList = new List<CpuCoreTopoInfo>();
                int totalLogical = 0;
                int grp0Count = 0;
                ulong grp0Mask = 0;
                int ptrSz = IntPtr.Size;
                long off = buf.ToInt64();
                long end = off + usedLen;
                while (off + 8 <= end)
                {
                    int rel = Marshal.ReadInt32(new IntPtr(off));
                    int sz = Marshal.ReadInt32(new IntPtr(off + 4));
                    if (sz <= 8 || off + sz > end) break;
                    IntPtr p = new IntPtr(off + 8);
                    if (rel == 0 && sz >= 8 + 24 + ptrSz + 2) // RelationProcessorCore
                    {
                        byte eff = Marshal.ReadByte(p, 1);
                        ushort grp = (ushort)Marshal.ReadInt16(p, 24 + ptrSz);
                        ulong mask = (ptrSz == 8) ? (ulong)Marshal.ReadInt64(p, 24) : (uint)Marshal.ReadInt32(p, 24);
                        if (grp == 0 && mask != 0)
                        {
                            List<int> ids = new List<int>();
                            for (int b = 0; b < 64; b++)
                            {
                                if ((mask & (1UL << b)) != 0) ids.Add(b);
                            }
                            if (ids.Count > 0)
                            {
                                CpuCoreTopoInfo ci = new CpuCoreTopoInfo();
                                ci.PrimaryCpu = ids[0];
                                ci.LogicalIds = ids.ToArray();
                                List<int> smt = new List<int>();
                                for (int k = 1; k < ids.Count; k++) smt.Add(ids[k]);
                                ci.SmtSiblings = smt.ToArray();
                                ci.EfficiencyClass = eff;
                                ci.IsPCore = true;
                                ci.CcdIndex = 0;
                                ci.L3CacheMB = 0;
                                coreList.Add(ci);
                            }
                        }
                    }
                    else if (rel == 2 && sz >= 8 + 32 + ptrSz + 2) // RelationCache
                    {
                        byte lvl = Marshal.ReadByte(p, 0);
                        uint cBytes = (uint)Marshal.ReadInt32(p, 4);
                        if (lvl == 3)
                        {
                            ushort gc = (ushort)Marshal.ReadInt16(p, 30);
                            int gCount = (gc > 0) ? (int)gc : 1;
                            int gaStride = ptrSz + 8;
                            for (int gci = 0; gci < gCount; gci++)
                            {
                                int goff = 32 + gci * gaStride;
                                if (8 + goff + ptrSz + 2 > sz) break;
                                ulong mask = (ptrSz == 8) ? (ulong)Marshal.ReadInt64(p, goff) : (uint)Marshal.ReadInt32(p, goff);
                                ushort grp = (ushort)Marshal.ReadInt16(p, goff + ptrSz);
                                if (grp == 0 && mask != 0)
                                {
                                    bool dup = false;
                                    for (int li = 0; li < l3Masks.Count; li++)
                                    {
                                        if (l3Masks[li] == mask) { dup = true; break; }
                                    }
                                    if (!dup)
                                    {
                                        l3Masks.Add(mask);
                                        l3SizesMb.Add((int)(cBytes / (1024u * 1024u)));
                                    }
                                }
                            }
                        }
                    }
                    else if (rel == 4 && sz >= 8 + 24 + 40 + ptrSz) // RelationGroup
                    {
                        ushort actGrp = (ushort)Marshal.ReadInt16(p, 2);
                        topo.ActiveGroupCount = actGrp > 0 ? (int)actGrp : 1;
                        int gStride = 40 + ptrSz;
                        for (int gi = 0; gi < topo.ActiveGroupCount; gi++)
                        {
                            int goff = 24 + gi * gStride;
                            if (8 + goff + gStride > sz) break;
                            byte actCpus = Marshal.ReadByte(p, goff + 1);
                            totalLogical += actCpus;
                            if (gi == 0)
                            {
                                grp0Count = actCpus;
                                grp0Mask = (ptrSz == 8) ? (ulong)Marshal.ReadInt64(p, goff + 40) : (uint)Marshal.ReadInt32(p, goff + 40);
                            }
                        }
                    }
                    off += sz;
                }

                coreList.Sort(delegate(CpuCoreTopoInfo a, CpuCoreTopoInfo b) { return a.PrimaryCpu.CompareTo(b.PrimaryCpu); });
                byte minEff = 255, maxEff = 0;
                for (int i = 0; i < coreList.Count; i++)
                {
                    if (coreList[i].EfficiencyClass < minEff) minEff = coreList[i].EfficiencyClass;
                    if (coreList[i].EfficiencyClass > maxEff) maxEff = coreList[i].EfficiencyClass;
                }
                bool isHybrid = (coreList.Count > 0 && minEff != maxEff);
                if (l3Masks.Count > 1)
                {
                    List<int> l3Order = new List<int>(l3Masks.Count);
                    for (int li = 0; li < l3Masks.Count; li++) l3Order.Add(li);
                    l3Order.Sort(delegate(int a, int b)
                    {
                        int ba = 64, bb = 64;
                        for (int bit = 0; bit < 64; bit++) { if ((l3Masks[a] & (1UL << bit)) != 0) { ba = bit; break; } }
                        for (int bit = 0; bit < 64; bit++) { if ((l3Masks[b] & (1UL << bit)) != 0) { bb = bit; break; } }
                        return ba.CompareTo(bb);
                    });
                    List<ulong> sortedM = new List<ulong>(l3Masks.Count);
                    List<int> sortedS = new List<int>(l3SizesMb.Count);
                    for (int li = 0; li < l3Order.Count; li++)
                    {
                        sortedM.Add(l3Masks[l3Order[li]]);
                        sortedS.Add(l3SizesMb[l3Order[li]]);
                    }
                    l3Masks = sortedM;
                    l3SizesMb = sortedS;
                }
                int primaryCcd = 0;
                int bestL3 = -1;
                for (int li = 0; li < l3SizesMb.Count; li++)
                {
                    if (l3SizesMb[li] > bestL3) { bestL3 = l3SizesMb[li]; primaryCcd = li; }
                }
                int[] schedByLp = new int[64];
                for (int si = 0; si < 64; si++) schedByLp[si] = -1;
                try
                {
                    uint csLen = 0;
                    GetSystemCpuSetInformation(IntPtr.Zero, 0, out csLen, IntPtr.Zero, 0);
                    if (csLen >= 32 && csLen <= 16u * 1024u * 1024u)
                    {
                        uint csAlloc = csLen;
                        IntPtr csBuf = Marshal.AllocHGlobal((int)csAlloc);
                        try
                        {
                            if (GetSystemCpuSetInformation(csBuf, csAlloc, out csLen, IntPtr.Zero, 0))
                            {
                                uint csUsed = csLen <= csAlloc ? csLen : csAlloc;
                                long coff = csBuf.ToInt64();
                                long cend = coff + csUsed;
                                while (coff + 32 <= cend)
                                {
                                    uint csz = (uint)Marshal.ReadInt32(new IntPtr(coff));
                                    int ctype = Marshal.ReadInt32(new IntPtr(coff + 4));
                                    if (csz < 32 || coff + csz > cend) break;
                                    if (ctype == 0)
                                    {
                                        IntPtr cp = new IntPtr(coff + 8);
                                        ushort cgrp = (ushort)Marshal.ReadInt16(cp, 4);
                                        byte clp = Marshal.ReadByte(cp, 6);
                                        byte csched = Marshal.ReadByte(cp, 12);
                                        if (cgrp == 0 && clp < 64) schedByLp[clp] = (int)csched;
                                    }
                                    coff += csz;
                                }
                            }
                        }
                        finally { Marshal.FreeHGlobal(csBuf); }
                    }
                }
                catch { }

                int minPL3 = int.MaxValue, maxPL3 = -1, pBestCcd = -1;
                for (int i = 0; i < coreList.Count; i++)
                {
                    CpuCoreTopoInfo c = coreList[i];
                    c.CoreIndex = i;
                    c.IsPCore = isHybrid ? (c.EfficiencyClass == maxEff) : true;
                    ulong cm = 1UL << c.PrimaryCpu;
                    for (int li = 0; li < l3Masks.Count; li++)
                    {
                        if ((l3Masks[li] & cm) != 0)
                        {
                            c.CcdIndex = li;
                            c.L3CacheMB = l3SizesMb[li];
                            break;
                        }
                    }
                    if (c.IsPCore && c.L3CacheMB > 0)
                    {
                        if (c.L3CacheMB < minPL3) minPL3 = c.L3CacheMB;
                        if (c.L3CacheMB > maxPL3) { maxPL3 = c.L3CacheMB; pBestCcd = c.CcdIndex; }
                    }
                    int sc = (c.PrimaryCpu >= 0 && c.PrimaryCpu < 64) ? schedByLp[c.PrimaryCpu] : -1;
                    if (sc < 0 && c.LogicalIds != null)
                    {
                        for (int k = 0; k < c.LogicalIds.Length; k++)
                        {
                            int id = c.LogicalIds[k];
                            if (id >= 0 && id < 64 && schedByLp[id] > sc) sc = schedByLp[id];
                        }
                    }
                    c.SchedulingClass = sc;
                    c.IsPreferredCore = false;
                }
                if (pBestCcd >= 0) primaryCcd = pBestCcd;
                bool hasAsymL3 = (l3SizesMb.Count >= 2 && maxPL3 > 0 && minPL3 < maxPL3);
                int minPriSched = int.MaxValue, maxPriSched = -1;
                int minNonZeroPriSched = int.MaxValue;
                for (int i = 0; i < coreList.Count; i++)
                {
                    CpuCoreTopoInfo c = coreList[i];
                    if (c.SchedulingClass >= 0 && c.IsPCore && (!hasAsymL3 || c.CcdIndex == primaryCcd))
                    {
                        if (c.SchedulingClass < minPriSched) minPriSched = c.SchedulingClass;
                        if (c.SchedulingClass > maxPriSched) maxPriSched = c.SchedulingClass;
                        if (c.CoreIndex != 0 && c.SchedulingClass < minNonZeroPriSched) minNonZeroPriSched = c.SchedulingClass;
                    }
                }
                bool hasSchedRank = (maxPriSched >= 0 && minPriSched < maxPriSched && minNonZeroPriSched < maxPriSched);
                if (hasSchedRank)
                {
                    for (int i = 0; i < coreList.Count; i++)
                    {
                        CpuCoreTopoInfo c = coreList[i];
                        if (c.IsPCore && (!hasAsymL3 || c.CcdIndex == primaryCcd) && c.SchedulingClass == maxPriSched)
                            c.IsPreferredCore = true;
                    }
                }
                if (grp0Count == 0)
                {
                    for (int i = 0; i < coreList.Count; i++)
                    {
                        grp0Count += coreList[i].LogicalIds.Length;
                        for (int k = 0; k < coreList[i].LogicalIds.Length; k++)
                            grp0Mask |= (1UL << coreList[i].LogicalIds[k]);
                    }
                }
                if (totalLogical == 0) totalLogical = grp0Count;
                topo.Ok = (coreList.Count > 0);
                topo.PhysicalCoreCount = coreList.Count;
                topo.LogicalCpuCount = totalLogical;
                topo.Group0LogicalCount = grp0Count;
                topo.Group0Mask = grp0Mask;
                topo.IsHybrid = isHybrid;
                topo.CcdCount = l3Masks.Count > 0 ? l3Masks.Count : 1;
                topo.IsMultiCcd = (l3Masks.Count >= 2);
                topo.HasAsymmetricL3 = hasAsymL3;
                topo.PrimaryCcdIndex = primaryCcd;
                topo.HasSchedulingClass = hasSchedRank;
                topo.MaxSchedulingClass = hasSchedRank ? maxPriSched : 0;
                topo.Cores = coreList.ToArray();
            }
            catch { }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
            if (topo.Ok) _cachedCpuTopology = topo;
            return topo;
        }

        // --- Trace active/connected Mouse / Keyboard / USB Audio / Camera / USB Disk peripherals up to their PCI xHCI controller ---
        static readonly Guid GUID_DEVPROP_BUSDESC_FMT = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2");
        static readonly Guid GUID_DEVPROP_ISCONNECTED_FMT = new Guid("83da6326-97a6-4088-9453-a1923f573b29");

        static bool IsDevNodeActiveConnected(IntPtr h, ref SP_DEVINFO_DATA d)
        {
            uint st = 0, prob = 0;
            if (CM_Get_DevNode_Status(out st, out prob, d.DevInst, 0) != 0) return false;
            if ((st & 0x00000008u) == 0 || (st & 0x00000400u) != 0) return false;
            DEVPROPKEY k = new DEVPROPKEY();
            k.fmtid = GUID_DEVPROP_ISCONNECTED_FMT;
            k.pid = 15; // DEVPKEY_Device_IsConnected
            uint pt = 0, req = 0;
            byte[] buf = new byte[16];
            if (SetupDiGetDevicePropertyW(h, ref d, ref k, out pt, buf, (uint)buf.Length, out req, 0) && req >= 1)
            {
                if (buf[0] == 0) return false;
            }
            return true;
        }

        static bool IsGenericUsbName(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return true;
            string t = s.Trim();
            if (t.IndexOf("Root Hub", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (t.StartsWith("Generic USB", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.StartsWith("Generic SuperSpeed", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.IndexOf("Rate Matching Hub", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (t.IndexOf("Hub", StringComparison.OrdinalIgnoreCase) >= 0 && (
                t.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.IndexOf("SuperSpeed", StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            if (t.Equals("USB Composite Device", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("HID-compliant mouse", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("HID Keyboard Device", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("HID-compliant game controller", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("USB Audio", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("USB Mass Storage Device", StringComparison.OrdinalIgnoreCase)) return true;
            if (t.Equals("Bluetooth Peripheral Device", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static string GetDevNodeBusDesc(uint devInst)
        {
            DEVPROPKEY k = new DEVPROPKEY();
            k.fmtid = GUID_DEVPROP_BUSDESC_FMT;
            k.pid = 4; // DEVPKEY_Device_BusReportedDeviceDesc
            uint pt = 0, len = 512;
            byte[] buf = new byte[512];
            if (CM_Get_DevNode_PropertyW(devInst, ref k, out pt, buf, ref len, 0) == 0 && len >= 2)
                return System.Text.Encoding.Unicode.GetString(buf, 0, ((int)Math.Min(len, (uint)buf.Length)) & ~1).TrimEnd('\0').Trim();
            return "";
        }

        // A REG_SZ / REG_MULTI_SZ device property by CM_DRP_* number ("" when missing); multi-strings keep their '\0' separators
        static string GetDevNodeRegString(uint devInst, uint prop)
        {
            if (devInst == 0) return "";
            uint rt, len = 1024;
            byte[] buf = new byte[1024];
            int cr = CM_Get_DevNode_Registry_PropertyW(devInst, prop, out rt, buf, ref len, 0);
            if (cr == 0x1A && len > 1024u && len <= 65536u) // CR_BUFFER_SMALL
            {
                buf = new byte[len];
                cr = CM_Get_DevNode_Registry_PropertyW(devInst, prop, out rt, buf, ref len, 0);
            }
            if (cr == 0 && len >= 2)
                return System.Text.Encoding.Unicode.GetString(buf, 0, ((int)Math.Min(len, (uint)buf.Length)) & ~1).TrimEnd('\0').Trim();
            return "";
        }

        // A USB hub between a device and its controller's root hub (in a monitor, keyboard or desk hub, or built into the PC).
        // Not the root hub, and not the Rate Matching Hub that older Intel chipsets put behind every USB 2.0 port.
        static bool IsUsbHubNode(uint devInst, string devId)
        {
            if (string.IsNullOrEmpty(devId) || devId.IndexOf("ROOT_HUB", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (devId.StartsWith("USB\\VID_8087&PID_0020", StringComparison.OrdinalIgnoreCase) ||
                devId.StartsWith("USB\\VID_8087&PID_0024", StringComparison.OrdinalIgnoreCase) ||
                devId.StartsWith("USB\\VID_8087&PID_8000", StringComparison.OrdinalIgnoreCase) ||
                devId.StartsWith("USB\\VID_8087&PID_8001", StringComparison.OrdinalIgnoreCase) ||
                devId.StartsWith("USB\\VID_8087&PID_8008", StringComparison.OrdinalIgnoreCase) ||
                devId.StartsWith("USB\\VID_8087&PID_8009", StringComparison.OrdinalIgnoreCase)) return false;
            if (GetDevNodeBusDesc(devInst).IndexOf("Rate Matching", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            // usbhub3 / usbhub, or a vendor USB 3 stack's own hub driver
            return GetDevNodeRegString(devInst, 0x05u).IndexOf("hub", StringComparison.OrdinalIgnoreCase) >= 0; // CM_DRP_SERVICE
        }

        // A keyboard that also reports a mouse (for mouse keys or macros): a boot keyboard interface and no boot mouse
        // interface. Mice and 2.4 GHz receivers with a keyboard interface for their extra buttons have a boot mouse one too.
        static bool IsBootKeyboardWithoutBootMouse(uint usbInst)
        {
            bool kbd = false, mouse = false;
            NoteHidBootProtocol(GetDevNodeRegString(usbInst, 0x03u), ref kbd, ref mouse); // CM_DRP_COMPATIBLEIDS
            uint child;
            if (CM_Get_Child(out child, usbInst, 0) == 0)
            {
                for (int n = 0; n < 32; n++)
                {
                    NoteHidBootProtocol(GetDevNodeRegString(child, 0x03u), ref kbd, ref mouse);
                    uint next;
                    if (CM_Get_Sibling(out next, child, 0) != 0) break;
                    child = next;
                }
            }
            return kbd && !mouse;
        }

        static void NoteHidBootProtocol(string compatibleIds, ref bool kbd, ref bool mouse)
        {
            if (compatibleIds.IndexOf("Class_03&SubClass_01&Prot_01", StringComparison.OrdinalIgnoreCase) >= 0) kbd = true;
            if (compatibleIds.IndexOf("Class_03&SubClass_01&Prot_02", StringComparison.OrdinalIgnoreCase) >= 0) mouse = true;
        }

        static bool IsXboxWirelessAdapter(string devId, string friendly, string desc)
        {
            if (!string.IsNullOrEmpty(devId) && (
                devId.IndexOf("VID_045E&PID_02E6", StringComparison.OrdinalIgnoreCase) >= 0 ||
                devId.IndexOf("VID_045E&PID_02FE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                devId.IndexOf("VID_045E&PID_02F0", StringComparison.OrdinalIgnoreCase) >= 0 ||
                devId.IndexOf("VID_045E&PID_02F1", StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            if (!string.IsNullOrEmpty(friendly) && (
                friendly.IndexOf("Xbox Wireless Adapter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                friendly.IndexOf("Xbox ACC", StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            if (!string.IsNullOrEmpty(desc) && (
                desc.IndexOf("Xbox Wireless Adapter", StringComparison.OrdinalIgnoreCase) >= 0 ||
                desc.IndexOf("Xbox ACC", StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            return false;
        }

        static bool IsGamepadOnboardAudioId(string devId)
        {
            if (string.IsNullOrEmpty(devId)) return false;
            return devId.IndexOf("VID_054C&PID_05C4", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   devId.IndexOf("VID_054C&PID_09CC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   devId.IndexOf("VID_054C&PID_0CE6", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   devId.IndexOf("VID_054C&PID_0DF2", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   devId.IndexOf("VID_054C&PID_0BA0", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static UsbControllerPeripheralInfo[] GetUsbPeripheralMap()
        {
            UsbInputPathInfo[] unusedPaths;
            return GetUsbPeripheralMap(out unusedPaths);
        }

        // The same walk, plus one entry per wired or Bluetooth mouse / controller: the controller it ends up on and
        // how many USB hubs sit in between (PC Health Check's Mouse & controller USB card)
        public static UsbControllerPeripheralInfo[] GetUsbPeripheralMap(out UsbInputPathInfo[] inputPaths)
        {
            List<UsbInputPathInfo> paths = new List<UsbInputPathInfo>();
            HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, UsbControllerPeripheralInfo> map = new Dictionary<string, UsbControllerPeripheralInfo>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, HashSet<string>> seenLabels = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, HashSet<string>> seenMice = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, HashSet<string>> seenControllers = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> controllerUsbNodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] classGuids = new string[] {
                "4d36e96f-e325-11ce-bfc1-08002be10318", // Mouse
                "4d36e96b-e325-11ce-bfc1-08002be10318", // Keyboard
                "d61ca365-5af4-4486-998b-9db4734c6ca3", // Xbox 360 / XInput USB & 2.4 GHz controllers
                "05f5cfe2-4733-4950-a6bb-07aad01a3a84", // Xbox One / Series GIP controllers
                "745a17a0-74d3-11d0-b6fe-00a0c90f57da", // HIDClass (strictly filtered to HID_DEVICE_SYSTEM_GAME gamepads)
                "4d36e96c-e325-11ce-bfc1-08002be10318", // Audio/Media
                "ca3e7ab9-b4c3-4ae6-8251-579ef933890f", // Camera
                "4d36e967-e325-11ce-bfc1-08002be10318", // Disk
                "4d36e972-e325-11ce-bfc1-08002be10318", // USB Network (Ethernet/Wi-Fi dongles)
                "6bdd1fc6-810f-11d0-bec7-08002be2092f", // USB Image / Capture
                "4d36e965-e325-11ce-bfc1-08002be10318", // CD/DVD drives
                "4d36e980-e325-11ce-bfc1-08002be10318"  // Floppy drives
            };
            string[] classTags = new string[] { "Mouse", "Keyboard", "Controller", "Controller", "HidGame", "Audio", "Camera", "Disk", "Network", "Capture", "Disk", "Disk" };

            System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
            Dictionary<uint, uint> parentCache = new Dictionary<uint, uint>();
            Dictionary<uint, string> devIdCache = new Dictionary<uint, string>();
            Dictionary<uint, string> busDescCache = new Dictionary<uint, string>();
            Dictionary<uint, bool> isHubCache = new Dictionary<uint, bool>();
            Dictionary<uint, string[]> pciMetaCache = new Dictionary<uint, string[]>();

            for (int ci = 0; ci < classGuids.Length; ci++)
            {
                Guid g = new Guid(classGuids[ci]);
                string rawTag = classTags[ci];
                IntPtr h = SetupDiGetClassDevsW(ref g, null, IntPtr.Zero, 2); // DIGCF_PRESENT
                if (h == IntPtr.Zero || h == new IntPtr(-1)) continue;
                try
                {
                    SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                    d.cbSize = (uint)Marshal.SizeOf(d);
                    for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                    {
                        if (!IsDevNodeActiveConnected(h, ref d)) continue;
                        string tag = rawTag;
                        sb.Clear();
                        string startId = (CM_Get_Device_IDW(d.DevInst, sb, sb.Capacity, 0) == 0) ? sb.ToString() : "";
                        if (tag == "HidGame")
                        {
                            if (startId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) ||
                                startId.IndexOf("VIGEM", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            string hwIds = GetDevStrProp(h, ref d, 1);   // SPDRP_HARDWAREID
                            bool isGameHid = (hwIds.IndexOf("HID_DEVICE_SYSTEM_GAME", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (!isGameHid)
                            {
                                string compIds = GetDevStrProp(h, ref d, 2); // SPDRP_COMPATIBLEIDS
                                isGameHid = (compIds.IndexOf("HID_DEVICE_SYSTEM_GAME", StringComparison.OrdinalIgnoreCase) >= 0);
                            }
                            if (!isGameHid) continue;
                            tag = "Controller";
                        }
                        else if (tag == "Controller")
                        {
                            if (startId.StartsWith("ROOT\\", StringComparison.OrdinalIgnoreCase) ||
                                startId.IndexOf("VIGEM", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        }
                        string friendly = GetDevStrProp(h, ref d, 12).Trim();
                        string desc = GetDevStrProp(h, ref d, 0).Trim();
                        if (tag == "Network")
                        {
                            if (!startId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase)) continue;
                            if (IsXboxWirelessAdapter(startId, friendly, desc)) continue;
                        }
                        if (tag == "Audio" && IsGamepadOnboardAudioId(startId)) continue;
                        bool viaUsb = startId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ||
                                      startId.StartsWith("XUSB\\", StringComparison.OrdinalIgnoreCase) ||
                                      startId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                                      startId.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase) ||
                                      startId.StartsWith("BTHLEDEVICE\\", StringComparison.OrdinalIgnoreCase) ||
                                      startId.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase);
                        bool isBt = startId.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                                    startId.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase) ||
                                    startId.StartsWith("BTHLEDEVICE\\", StringComparison.OrdinalIgnoreCase);
                        string bestName = "";
                        string b0 = GetDevNodeBusDesc(d.DevInst);
                        if (!IsGenericUsbName(b0)) bestName = b0;
                        else if (!IsGenericUsbName(friendly)) bestName = friendly;

                        string ownUsbDevId = "";
                        uint ownUsbInst = 0;
                        if (startId.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) &&
                            startId.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            ownUsbDevId = startId;
                            ownUsbInst = d.DevInst;
                        }
                        bool isOwnControllerAudio = false;
                        uint cur = d.DevInst;
                        string pciId = "";
                        uint pciInst = 0;
                        int hubCount = 0;
                        for (int depth = 0; depth < 16; depth++)
                        {
                            uint par;
                            if (!parentCache.TryGetValue(cur, out par))
                            {
                                if (CM_Get_Parent(out par, cur, 0) != 0) par = 0;
                                parentCache[cur] = par;
                            }
                            if (par == 0) break;
                            string pid;
                            if (!devIdCache.TryGetValue(par, out pid))
                            {
                                sb.Clear();
                                pid = (CM_Get_Device_IDW(par, sb, sb.Capacity, 0) == 0) ? sb.ToString() : "";
                                devIdCache[par] = pid;
                            }
                            if (pid.Length == 0) break;
                            if (pid.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                            {
                                pciId = pid;
                                pciInst = par;
                                break;
                            }
                            if (!isBt && (tag == "Mouse" || tag == "Controller"))
                            {
                                bool isHub;
                                if (!isHubCache.TryGetValue(par, out isHub))
                                {
                                    isHub = IsUsbHubNode(par, pid);
                                    isHubCache[par] = isHub;
                                }
                                if (isHub) hubCount++;
                            }
                            if (string.IsNullOrEmpty(ownUsbDevId) &&
                                pid.StartsWith("USB\\VID_", StringComparison.OrdinalIgnoreCase) &&
                                pid.IndexOf("&MI_", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                ownUsbDevId = pid;
                                ownUsbInst = par;
                            }
                            if (tag == "Audio" && (controllerUsbNodes.Contains(pid) || IsGamepadOnboardAudioId(pid)))
                            {
                                isOwnControllerAudio = true;
                            }
                            if (pid.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("XUSB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("IUSB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("IUSB3HUB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("NUSB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("NUSB3HUB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("RUSB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("RUSB3HUB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("AMDUSB30\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("AMDHUB30\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("ASMEDIAUSBD_HUB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("ASMTHUB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("ETRONUSB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("ETRONHUB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("FLUSB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("FTHUB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("VUSB3HUB\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("VIAHUB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("TIUSB3\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("BTH\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("BTHLEDEVICE\\", StringComparison.OrdinalIgnoreCase))
                            {
                                viaUsb = true;
                            }
                            if (pid.StartsWith("BTH\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("BTHENUM\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("BTHLE\\", StringComparison.OrdinalIgnoreCase) ||
                                pid.StartsWith("BTHLEDEVICE\\", StringComparison.OrdinalIgnoreCase))
                            {
                                isBt = true;
                            }
                            if (string.IsNullOrEmpty(bestName) &&
                                pid.IndexOf("ROOT_HUB", StringComparison.OrdinalIgnoreCase) < 0)
                            {
                                string bn;
                                if (!busDescCache.TryGetValue(par, out bn))
                                {
                                    bn = GetDevNodeBusDesc(par);
                                    busDescCache[par] = bn;
                                }
                                if (!IsGenericUsbName(bn)) bestName = bn;
                            }
                            cur = par;
                        }
                        if (string.IsNullOrEmpty(pciId) || !viaUsb) continue;
                        if (tag == "Audio" && isOwnControllerAudio) continue;
                        // Only wired USB controllers own a dedicated USB device node; Bluetooth controllers share the
                        // PC's USB Bluetooth radio, so adding their radio node would suppress all Bluetooth audio.
                        if (tag == "Controller" && !isBt && !string.IsNullOrEmpty(ownUsbDevId))
                        {
                            controllerUsbNodes.Add(ownUsbDevId);
                        }
                        if (string.IsNullOrEmpty(bestName))
                        {
                            if (!IsGenericUsbName(friendly)) bestName = friendly;
                            else if (!IsGenericUsbName(desc)) bestName = desc;
                            else bestName = !string.IsNullOrEmpty(friendly) ? friendly : (!string.IsNullOrEmpty(desc) ? desc : tag);
                        }

                        UsbControllerPeripheralInfo entry;
                        if (!map.TryGetValue(pciId, out entry))
                        {
                            entry = new UsbControllerPeripheralInfo();
                            entry.PciPnpId = pciId;
                            map[pciId] = entry;
                            seenLabels[pciId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            seenMice[pciId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            seenControllers[pciId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        }
                        if (tag == "Mouse")
                        {
                            entry.HasMouse = true;
                            if (!isBt)
                            {
                                entry.HasWiredMouse = true;
                                seenMice[pciId].Add(bestName);
                            }
                        }
                        else if (tag == "Keyboard") entry.HasKeyboard = true;
                        else if (tag == "Controller")
                        {
                            entry.HasController = true;
                            if (!isBt)
                            {
                                entry.HasWiredController = true;
                                seenControllers[pciId].Add(bestName);
                            }
                        }
                        else if (tag == "Audio") entry.HasAudio = true;
                        else if (tag == "Camera") entry.HasCamera = true;
                        else if (tag == "Disk") entry.HasDisk = true;
                        else if (tag == "Network") entry.HasNetwork = true;
                        else if (tag == "Capture") entry.HasCapture = true;
                        seenLabels[pciId].Add(bestName + " (" + tag + (isBt ? " [Bluetooth]" : "") + ")");
                        if (tag == "Mouse" || tag == "Controller")
                        {
                            // One entry per device: a mouse with several HID interfaces counts once. A Bluetooth device's
                            // first USB parent is the Bluetooth radio, so those are told apart by name instead.
                            string pathKey = tag + "|" + ((!isBt && !string.IsNullOrEmpty(ownUsbDevId)) ? ownUsbDevId : (bestName + "|" + pciId + "|" + (isBt ? "bt" : "")));
                            if (seenPaths.Add(pathKey))
                            {
                                UsbInputPathInfo p = new UsbInputPathInfo();
                                p.Tag = tag;
                                p.Name = bestName;
                                p.IsBluetooth = isBt;
                                p.IsKeyboard = (tag == "Mouse" && !isBt && ownUsbInst != 0 && IsBootKeyboardWithoutBootMouse(ownUsbInst));
                                p.HubCount = isBt ? 0 : hubCount;
                                p.PciPnpId = pciId;
                                string[] pm;
                                if (!pciMetaCache.TryGetValue(pciInst, out pm))
                                {
                                    string cn = GetDevNodeRegString(pciInst, 0x0Du); // CM_DRP_FRIENDLYNAME
                                    if (string.IsNullOrEmpty(cn)) cn = GetDevNodeRegString(pciInst, 0x01u); // CM_DRP_DEVICEDESC
                                    pm = new string[] {
                                        cn,
                                        GetDevNodeRegString(pciInst, 0x05u), // CM_DRP_SERVICE
                                        GetDevNodeRegString(pciInst, 0x03u).Replace('\0', ';').Trim(';') // CM_DRP_COMPATIBLEIDS
                                    };
                                    pciMetaCache[pciInst] = pm;
                                }
                                p.ControllerName = pm[0];
                                p.ControllerService = pm[1];
                                p.ControllerCompatibleIds = pm[2];
                                paths.Add(p);
                            }
                        }
                    }
                }
                finally
                {
                    SetupDiDestroyDeviceInfoList(h);
                }
            }

            List<UsbControllerPeripheralInfo> result = new List<UsbControllerPeripheralInfo>();
            foreach (KeyValuePair<string, UsbControllerPeripheralInfo> kv in map)
            {
                UsbControllerPeripheralInfo e = kv.Value;
                e.SharedWithHighBandwidth = (e.HasAudio || e.HasCamera || e.HasDisk || e.HasNetwork || e.HasCapture);
                List<string> mList = new List<string>(seenMice[kv.Key]);
                mList.Sort(StringComparer.OrdinalIgnoreCase);
                e.MouseNames = mList.ToArray();
                List<string> cList = new List<string>(seenControllers[kv.Key]);
                cList.Sort(StringComparer.OrdinalIgnoreCase);
                e.ControllerNames = cList.ToArray();
                List<string> lList = new List<string>(seenLabels[kv.Key]);
                lList.Sort(StringComparer.OrdinalIgnoreCase);
                e.DeviceLabels = lList.ToArray();
                e.SummaryText = string.Join(", ", e.DeviceLabels);
                result.Add(e);
            }
            inputPaths = paths.ToArray();
            return result.ToArray();
        }

        static bool TryGetDevNodeRegUInt32(uint devInst, uint prop, out uint val)
        {
            val = 0;
            uint rt, len = 4;
            byte[] buf = new byte[4];
            if (CM_Get_DevNode_Registry_PropertyW(devInst, prop, out rt, buf, ref len, 0) == 0 && len == 4)
            {
                val = BitConverter.ToUInt32(buf, 0);
                return true;
            }
            return false;
        }

        static PciUsbPathInfo BuildPciUsbPathInfo(uint devInst, string pnpId, System.Text.StringBuilder sb)
        {
            uint busU, addrU;
            int bus = TryGetDevNodeRegUInt32(devInst, 0x16u, out busU) ? unchecked((int)busU) : -1;
            bool hasAddr = TryGetDevNodeRegUInt32(devInst, 0x1Du, out addrU);
            List<string> ancestors = new List<string>();
            uint cur = devInst;
            uint rootInst = 0;
            string rootId = "";
            for (int hop = 0; hop < 12; hop++)
            {
                uint par;
                if (CM_Get_Parent(out par, cur, 0) != 0) break;
                sb.Clear();
                if (CM_Get_Device_IDW(par, sb, sb.Capacity, 0) != 0) break;
                string pid = sb.ToString();
                if (!pid.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) break;
                ancestors.Add(pid);
                rootInst = par;
                rootId = pid;
                cur = par;
            }
            uint rBusU = 0, rAddrU = 0;
            int rBus = (rootInst != 0 && TryGetDevNodeRegUInt32(rootInst, 0x16u, out rBusU)) ? unchecked((int)rBusU) : -1;
            bool hasRAddr = (rootInst != 0 && TryGetDevNodeRegUInt32(rootInst, 0x1Du, out rAddrU));
            PciUsbPathInfo item = new PciUsbPathInfo();
            item.PnpDeviceId = pnpId;
            item.BusNumber = bus;
            item.PciDevice = hasAddr ? (int)((addrU >> 16) & 0x1Fu) : -1;
            item.PciFunction = hasAddr ? (int)(addrU & 0x7u) : -1;
            item.PciHopCount = ancestors.Count;
            item.RootPortPnpId = rootId;
            item.RootPortBus = rBus;
            item.RootPortDevice = hasRAddr ? (int)((rAddrU >> 16) & 0x1Fu) : -1;
            item.RootPortFunction = hasRAddr ? (int)(rAddrU & 0x7u) : -1;
            item.AncestorIds = ancestors.ToArray();
            return item;
        }

        public static PciUsbPathInfo[] GetPciUsbPaths()
        {
            List<PciUsbPathInfo> list = new List<PciUsbPathInfo>();
            Guid g = GUID_DEVCLASS_USB;
            IntPtr h = SetupDiGetClassDevsW(ref g, "PCI", IntPtr.Zero, 2); // DIGCF_PRESENT
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return list.ToArray();
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    sb.Clear();
                    uint req;
                    if (!SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) || sb.Length == 0) continue;
                    list.Add(BuildPciUsbPathInfo(d.DevInst, sb.ToString(), sb));
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(h);
            }
            return list.ToArray();
        }

        // --- Active Power Plan AC Core Parking values via powrprof.dll (no child process) ---
        public static CoreParkingAcInfo GetCoreParkingAc()
        {
            CoreParkingAcInfo info = new CoreParkingAcInfo();
            info.Ok = false;
            info.SchemeGuid = "";
            info.MinCoresAc = -1;
            info.MinCores1Ac = -1;
            IntPtr pGuid = IntPtr.Zero;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out pGuid) != 0 || pGuid == IntPtr.Zero) return info;
                Guid sch = (Guid)Marshal.PtrToStructure(pGuid, typeof(Guid));
                info.SchemeGuid = sch.ToString();
                Guid sub = new Guid("54533251-82be-4824-96c1-47b60b740d00");
                Guid c0 = new Guid("0cc5b647-c1df-4637-891a-dec35c318583");
                Guid c1 = new Guid("0cc5b647-c1df-4637-891a-dec35c318584");
                uint v0 = 0, v1 = 0;
                if (PowerReadACValueIndex(IntPtr.Zero, ref sch, ref sub, ref c0, out v0) == 0) info.MinCoresAc = (int)v0;
                if (PowerReadACValueIndex(IntPtr.Zero, ref sch, ref sub, ref c1, out v1) == 0) info.MinCores1Ac = (int)v1;
                info.Ok = (info.MinCoresAc >= 0 || info.MinCores1Ac >= 0);
            }
            catch { }
            finally
            {
                if (pGuid != IntPtr.Zero) LocalFree(pGuid);
            }
            return info;
        }

        public static int ReadPowerAcValueIndex(string schemeGuid, string subGroupGuid, string settingGuid)
        {
            uint val;
            if (TryReadPowerAcValueIndex(schemeGuid, subGroupGuid, settingGuid, out val) == 0)
                return unchecked((int)val);
            return -1;
        }

        // Returns Win32 status code (0 = ok, 2/1168 = setting not found, -1 = invalid GUID / exception).
        public static int TryReadPowerAcValueIndex(string schemeGuid, string subGroupGuid, string settingGuid, out uint value)
        {
            value = 0;
            try
            {
                Guid sch = new Guid(schemeGuid);
                Guid sub = new Guid(subGroupGuid);
                Guid set = new Guid(settingGuid);
                return unchecked((int)PowerReadACValueIndex(IntPtr.Zero, ref sch, ref sub, ref set, out value));
            }
            catch
            {
                return -1;
            }
        }
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern IntPtr NvQueryInterface(uint id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvInitDel();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvUnloadDel();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvGetPriDispDel(out uint displayId);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvGetMonCapsDel(uint displayId, byte[] pCaps);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvCreateSessDel(out IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvDestroySessDel(IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvLoadSettDel(IntPtr hSession);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvGetBaseProfDel(IntPtr hSession, out IntPtr hProfile);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int NvGetSettDel(IntPtr hSession, IntPtr hProfile, uint settingId, byte[] pSetting);

        static T GetNvFn<T>(uint id) where T : class
        {
            IntPtr p = NvQueryInterface(id);
            return p == IntPtr.Zero ? null : (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void QueryNvidiaVrr(GpuVrrInfo info)
        {
            try
            {
                NvInitDel nvInit = GetNvFn<NvInitDel>(0x0150E828u);
                NvUnloadDel nvUnload = GetNvFn<NvUnloadDel>(0xD22BDD7Eu);
                NvGetPriDispDel getPri = GetNvFn<NvGetPriDispDel>(0x1E9D8A31u);
                NvGetMonCapsDel getCaps = GetNvFn<NvGetMonCapsDel>(0x3B05C7E1u);
                if (nvInit == null || getPri == null || getCaps == null) return;
                if (nvInit() != 0) return;
                try
                {
                    uint priId = 0;
                    if (getPri(out priId) != 0 || priId == 0) return;

                    byte[] cbuf = new byte[68];
                    BitConverter.GetBytes((uint)(68u | (1u << 16))).CopyTo(cbuf, 0);
                    BitConverter.GetBytes((ushort)68).CopyTo(cbuf, 4);
                    BitConverter.GetBytes((uint)0x1002u).CopyTo(cbuf, 8); // NV_MONITOR_CAPS_TYPE_GENERIC
                    if (getCaps(priId, cbuf) != 0 || (cbuf[16] & 0x01) == 0) return;

                    byte flags = cbuf[17];
                    bool suppVrr = (flags & 0x01) != 0;
                    bool isTrue = (flags & 0x04) != 0;
                    bool curVrr = (flags & 0x10) != 0;

                    int vrrMode = -1;
                    if (curVrr)
                    {
                        NvCreateSessDel createSess = GetNvFn<NvCreateSessDel>(0x0694D52Eu);
                        NvDestroySessDel destroySess = GetNvFn<NvDestroySessDel>(0xDAD9CFF8u);
                        NvLoadSettDel loadSett = GetNvFn<NvLoadSettDel>(0x375DBD6Bu);
                        NvGetBaseProfDel getBase = GetNvFn<NvGetBaseProfDel>(0xDA8466A0u);
                        NvGetSettDel getSett = GetNvFn<NvGetSettDel>(0x73BF8338u);
                        if (createSess != null && destroySess != null && loadSett != null && getBase != null && getSett != null)
                        {
                            IntPtr hSess = IntPtr.Zero;
                            if (createSess(out hSess) == 0 && hSess != IntPtr.Zero)
                            {
                                try
                                {
                                    IntPtr hProf = IntPtr.Zero;
                                    if (loadSett(hSess) == 0 && getBase(hSess, out hProf) == 0 && hProf != IntPtr.Zero)
                                    {
                                        byte[] sbuf = new byte[12320];
                                        BitConverter.GetBytes((uint)0x00013020u).CopyTo(sbuf, 0); // NVDRS_SETTING_VER1
                                        int rG = getSett(hSess, hProf, 0x1194F158u, sbuf); // VRR_MODE_ID
                                        if (rG != 0)
                                        {
                                            Array.Clear(sbuf, 0, sbuf.Length);
                                            BitConverter.GetBytes((uint)0x00013020u).CopyTo(sbuf, 0);
                                            rG = getSett(hSess, hProf, 0x1094F1F7u, sbuf); // VRRREQUESTSTATE_ID
                                        }
                                        if (rG == 0)
                                        {
                                            vrrMode = (int)BitConverter.ToUInt32(sbuf, 8220);
                                        }
                                    }
                                }
                                finally
                                {
                                    destroySess(hSess);
                                }
                            }
                        }
                    }

                    info.Detected = true;
                    info.Vendor = "NVIDIA";
                    info.IsTrueGsync = isTrue;
                    info.TechName = isTrue ? "G-SYNC" : "G-SYNC Compatible";
                    info.MonitorSupportsVrr = suppVrr;
                    info.NvVrrMode = vrrMode;
                    info.ActiveOnPrimary = curVrr && (vrrMode != 0);
                }
                finally
                {
                    if (nvUnload != null) nvUnload();
                }
            }
            catch { }
        }

        [DllImport("amdadlx64.dll", EntryPoint = "ADLXQueryFullVersion", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int AdlxQueryFullVersion(out ulong fullVersion);

        [DllImport("amdadlx64.dll", EntryPoint = "ADLXInitialize", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int AdlxInitialize(ulong version, out IntPtr ppSystem);

        [DllImport("amdadlx64.dll", EntryPoint = "ADLXTerminate", CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int AdlxTerminate();

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxReleaseDel(IntPtr pThis);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxGetDispSvcDel(IntPtr pThis, out IntPtr ppDispSvc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxGetDisplaysDel(IntPtr pThis, out IntPtr ppList);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxGetFreeSyncDel(IntPtr pThis, IntPtr pDisp, out IntPtr ppFs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate uint AdlxListUIntDel(IntPtr pThis);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxListAtDel(IntPtr pThis, uint loc, out IntPtr ppItem);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxDispResDel(IntPtr pThis, out int maxH, out int maxV);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxDispHzDel(IntPtr pThis, out double hz);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int AdlxFsBoolDel(IntPtr pThis, out byte val);

        static T GetVtblFn<T>(IntPtr pObj, int slot) where T : class
        {
            if (pObj == IntPtr.Zero) return null;
            IntPtr vtbl = Marshal.ReadIntPtr(pObj);
            if (vtbl == IntPtr.Zero) return null;
            IntPtr fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return fn == IntPtr.Zero ? null : (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
        }

        static void AdlxReleaseObj(IntPtr pObj)
        {
            if (pObj == IntPtr.Zero) return;
            try
            {
                AdlxReleaseDel rel = GetVtblFn<AdlxReleaseDel>(pObj, 1);
                if (rel != null) rel(pObj);
            }
            catch { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void QueryAmdVrr(GpuVrrInfo info, int priW, int priH, int priHz)
        {
            bool initialized = false;
            try
            {
                ulong ver = 0;
                if (AdlxQueryFullVersion(out ver) != 0) return;
                // Hardcoded vtable slots below match the ADLX 1.x ABI only (major version in bits 48..63)
                ulong majorVer = (ver >> 48) & 0xFFFFUL;
                if (majorVer != 1UL) return;
                IntPtr pSys = IntPtr.Zero;
                if (AdlxInitialize(ver, out pSys) != 0 || pSys == IntPtr.Zero) return;
                initialized = true;

                IntPtr pDispSvc = IntPtr.Zero;
                IntPtr pDispList = IntPtr.Zero;
                try
                {
                    AdlxGetDispSvcDel getSvc = GetVtblFn<AdlxGetDispSvcDel>(pSys, 3); // IADLXSystemVtbl::GetDisplaysServices
                    if (getSvc == null || getSvc(pSys, out pDispSvc) != 0 || pDispSvc == IntPtr.Zero) return;

                    AdlxGetDisplaysDel getDisps = GetVtblFn<AdlxGetDisplaysDel>(pDispSvc, 4); // IADLXDisplayServicesVtbl::GetDisplays
                    AdlxGetFreeSyncDel getFs = GetVtblFn<AdlxGetFreeSyncDel>(pDispSvc, 9); // IADLXDisplayServicesVtbl::GetFreeSync
                    if (getDisps == null || getFs == null) return;
                    if (getDisps(pDispSvc, out pDispList) != 0 || pDispList == IntPtr.Zero) return;

                    AdlxListUIntDel getBegin = GetVtblFn<AdlxListUIntDel>(pDispList, 5); // Begin
                    AdlxListUIntDel getEnd = GetVtblFn<AdlxListUIntDel>(pDispList, 6); // End
                    AdlxListAtDel getAt = GetVtblFn<AdlxListAtDel>(pDispList, 11); // At_DisplayList
                    if (getBegin == null || getEnd == null || getAt == null) return;

                    uint beg = getBegin(pDispList);
                    uint end = getEnd(pDispList);
                    if (end < beg) return;
                    uint dispCount = end - beg;
                    if (dispCount > 32u) dispCount = 32u;

                    bool priMatched = false, priSupp = false, priEn = false;
                    bool resMatched = false, resSupp = false, resEn = false;
                    bool anySupp = false, anyEn = false;
                    int validCount = 0;

                    for (uint dIdx = 0; dIdx < dispCount; dIdx++)
                    {
                        uint i = beg + dIdx;
                        IntPtr pDisp = IntPtr.Zero;
                        if (getAt(pDispList, i, out pDisp) != 0 || pDisp == IntPtr.Zero) continue;
                        try
                        {
                            int dw = 0, dh = 0;
                            double dhz = 0;
                            AdlxDispResDel getRes = GetVtblFn<AdlxDispResDel>(pDisp, 8);
                            AdlxDispHzDel getHz = GetVtblFn<AdlxDispHzDel>(pDisp, 9);
                            if (getRes != null) getRes(pDisp, out dw, out dh);
                            if (getHz != null) getHz(pDisp, out dhz);

                            IntPtr pFs = IntPtr.Zero;
                            if (getFs(pDispSvc, pDisp, out pFs) == 0 && pFs != IntPtr.Zero)
                            {
                                try
                                {
                                    AdlxFsBoolDel isSuppFn = GetVtblFn<AdlxFsBoolDel>(pFs, 3);
                                    AdlxFsBoolDel isEnFn = GetVtblFn<AdlxFsBoolDel>(pFs, 4);
                                    byte bSupp = 0, bEn = 0;
                                    if (isSuppFn != null && isSuppFn(pFs, out bSupp) == 0)
                                    {
                                        bool supp = (bSupp != 0);
                                        bool en = false;
                                        if (supp && isEnFn != null && isEnFn(pFs, out bEn) == 0) en = (bEn != 0);
                                        validCount++;
                                        if (supp) anySupp = true;
                                        if (supp && en) anyEn = true;
                                        if (priW > 0 && dw == priW && dh == priH)
                                        {
                                            if (priHz > 0 && Math.Abs(dhz - priHz) < 2.0 && !priMatched)
                                            {
                                                priMatched = true; priSupp = supp; priEn = en;
                                            }
                                            else if (!resMatched)
                                            {
                                                resMatched = true; resSupp = supp; resEn = en;
                                            }
                                        }
                                    }
                                }
                                finally
                                {
                                    AdlxReleaseObj(pFs);
                                }
                            }
                        }
                        finally
                        {
                            AdlxReleaseObj(pDisp);
                        }
                    }

                    if (validCount > 0)
                    {
                        bool finalSupp = priMatched ? priSupp : (resMatched ? resSupp : anySupp);
                        bool finalEn = priMatched ? priEn : (resMatched ? resEn : anyEn);
                        info.Detected = true;
                        info.Vendor = "AMD";
                        info.TechName = "FreeSync";
                        info.MonitorSupportsVrr = finalSupp;
                        info.ActiveOnPrimary = finalSupp && finalEn;
                    }
                }
                finally
                {
                    AdlxReleaseObj(pDispList);
                    AdlxReleaseObj(pDispSvc);
                }
            }
            catch { }
            finally
            {
                if (initialized)
                {
                    try { AdlxTerminate(); } catch { }
                }
            }
        }

        private static readonly object _vrrSync = new object();

        public static GpuVrrInfo GetGpuVrrStatus()
        {
            GpuVrrInfo info = new GpuVrrInfo();
            info.Detected = false;
            info.Vendor = "";
            info.TechName = "";
            info.NvVrrMode = -1;
            if (IntPtr.Size != 8) return info;

            string priDevId = "";
            int priW = 0, priH = 0, priHz = 0;
            for (uint i = 0; i < 32; i++)
            {
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf(dd);
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if ((dd.StateFlags & 0x1) == 0) continue;
                bool isPri = (dd.StateFlags & 0x4) != 0;
                if (isPri || priDevId.Length == 0)
                {
                    priDevId = dd.DeviceID ?? "";
                    priW = 0; priH = 0; priHz = 0;
                    DEVMODE cur = new DEVMODE();
                    cur.dmSize = (short)Marshal.SizeOf(cur);
                    if (EnumDisplaySettings(dd.DeviceName, -1, ref cur))
                    {
                        bool rot90 = ((cur.dmFields & 0x80) != 0) && (cur.dmDisplayOrientation == 1 || cur.dmDisplayOrientation == 3);
                        priW = rot90 ? cur.dmPelsHeight : cur.dmPelsWidth;
                        priH = rot90 ? cur.dmPelsWidth : cur.dmPelsHeight;
                        priHz = cur.dmDisplayFrequency;
                    }
                    if (isPri) break;
                }
            }

            lock (_vrrSync)
            {
                if (priDevId.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll")))
                        QueryNvidiaVrr(info);
                }
                else if (priDevId.IndexOf("VEN_1002", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (File.Exists(Path.Combine(Environment.SystemDirectory, "amdadlx64.dll")))
                        QueryAmdVrr(info, priW, priH, priHz);
                }
            }
            return info;
        }
    }
}

// --- 6. DpcBench (ZhDpcTimer, ZhDpcSnap, ZhEtlDpcParser) ---
namespace ZeroHook.DpcBench
{
    public sealed class ZhDpcTimerResult
    {
        public int Count;
        public bool HighResolution;
        public double TimerResMs;
        public double MedianUs;
        public double P90ExtraUs;
        public double P99ExtraUs;
        public double P999ExtraUs;
        public double WorstExtraUs;
        public int Over100;
        public int Over500;
        public int Over1000;
        public int GcSkipped;
        public int GcOver500;
        public bool EcoQosDisabled;
        public ZhDpcTimerSpike[] WorstStalls;
    }

    public sealed class ZhDpcTimerSpike
    {
        public double ExtraUs;
        public double AtSec;
    }

    public sealed class ZhDpcPowerStatus
    {
        public bool Ok;
        public bool OnBattery;
        public int BatteryPercent;
        public bool BatterySaver;
    }

    public static class ZhDpcTimer
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr argument, bool resume);
        [DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")]
        static extern bool SetThreadPriority(IntPtr thread, int priority);
        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint milliseconds);
        [DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint milliseconds);
        [DllImport("ntdll.dll")]
        static extern int NtQueryTimerResolution(out uint max, out uint min, out uint cur);
        [StructLayout(LayoutKind.Sequential)]
        struct THREAD_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetThreadInformation(IntPtr thread, int infoClass, ref THREAD_POWER_THROTTLING_STATE info, uint size);
        [StructLayout(LayoutKind.Sequential)]
        struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint flags);

        static readonly object sync = new object();
        static volatile bool cancelFlag;
        static volatile bool running;
        static Thread worker;
        public static volatile ZhDpcTimerResult LastResult;
        // The measured seconds as QueryPerformanceCounter (Stopwatch) values, from the first sample's start to the last
        // sample's end; 0 until a measurement has taken a sample. ZhEtlDpcParser.Parse counts only the kernel trace's
        // events inside them, so ZeroHook starting the trace before them and stopping it after them isn't counted.
        static long windowStartQpc;
        static long windowEndQpc;
        public static long WindowStartQpc { get { return Interlocked.Read(ref windowStartQpc); } }
        public static long WindowEndQpc { get { return Interlocked.Read(ref windowEndQpc); } }

        public static bool IsRunning { get { return running; } }

        public static void Start(int seconds)
        {
            if (seconds < 1) seconds = 1;
            if (seconds > 3600) seconds = 3600;
            lock (sync)
            {
                if (running) return;
                cancelFlag = false;
                LastResult = null;
                Interlocked.Exchange(ref windowStartQpc, 0L);
                Interlocked.Exchange(ref windowEndQpc, 0L);
                running = true;
                Thread w = new Thread(delegate() { Run(seconds); });
                w.IsBackground = true;
                worker = w;
                try { w.Start(); }
                catch
                {
                    running = false;
                    worker = null;
                    throw;
                }
            }
        }

        public static void Cancel() { cancelFlag = true; }
        public static void Join()
        {
            Thread w;
            lock (sync) { w = worker; }
            if (w != null) w.Join();
        }

        // Keeps the screen on and the PC awake while a check runs (on), or ends that (off). The request belongs to the
        // calling thread and Windows ends it when that thread ends, so it never outlasts ZeroHook; nothing is saved.
        public static bool KeepAwake(bool on)
        {
            // ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED, or ES_CONTINUOUS alone to end the request
            return SetThreadExecutionState(on ? 0x80000003u : 0x80000000u) != 0;
        }

        public static ZhDpcPowerStatus GetPowerStatus()
        {
            ZhDpcPowerStatus ps = new ZhDpcPowerStatus();
            ps.BatteryPercent = -1;
            try
            {
                SYSTEM_POWER_STATUS s;
                if (GetSystemPowerStatus(out s))
                {
                    ps.Ok = true;
                    ps.OnBattery = (s.ACLineStatus == 0 && (s.BatteryFlag & 128) == 0);
                    ps.BatteryPercent = (s.BatteryLifePercent <= 100) ? (int)s.BatteryLifePercent : -1;
                    ps.BatterySaver = (s.SystemStatusFlag == 1);
                }
            }
            catch { }
            return ps;
        }

        static double Quantile(double[] sorted, double q)
        {
            int i = (int)Math.Round(q * (sorted.Length - 1));
            if (i < 0) i = 0;
            if (i >= sorted.Length) i = sorted.Length - 1;
            return sorted[i];
        }

        public static ZhDpcTimerResult Summarize(double[] late, bool[] gc, int n, bool hiRes, double timerResMs)
        {
            return Summarize(late, gc, null, n, hiRes, timerResMs);
        }

        public static ZhDpcTimerResult Summarize(double[] late, bool[] gc, double[] atSec, int n, bool hiRes, double timerResMs)
        {
            ZhDpcTimerResult res = new ZhDpcTimerResult();
            res.HighResolution = hiRes;
            res.TimerResMs = timerResMs;
            res.WorstStalls = new ZhDpcTimerSpike[0];
            if (late == null || n <= 0) return res;
            if (n > late.Length) n = late.Length;
            int cleanCount = 0;
            for (int i = 0; i < n; i++)
            {
                bool isGc = (gc != null && i < gc.Length && gc[i]);
                if (!isGc) cleanCount++;
            }
            bool useCleanOnly = (cleanCount > 0);
            int useN = useCleanOnly ? cleanCount : n;
            double[] vals = new double[useN];
            int vi = 0;
            for (int i = 0; i < n; i++)
            {
                bool isGc = (gc != null && i < gc.Length && gc[i]);
                if (useCleanOnly && isGc) continue;
                vals[vi++] = late[i];
            }
            Array.Sort(vals);
            double med = Quantile(vals, 0.5);
            res.Count = useN;
            res.MedianUs = med;
            ZhDpcTimerSpike[] topStalls = new ZhDpcTimerSpike[3];
            int stallCount = 0;
            for (int i = 0; i < n; i++)
            {
                bool isGc = (gc != null && i < gc.Length && gc[i]);
                double ex = late[i] - med;
                if (isGc)
                {
                    res.GcSkipped++;
                    if (ex > 500.0) res.GcOver500++;
                    if (useCleanOnly) continue;
                }
                if (ex > 100.0) res.Over100++;
                if (ex > 500.0)
                {
                    res.Over500++;
                    if (atSec != null && i < atSec.Length && (stallCount < 3 || ex > topStalls[2].ExtraUs))
                    {
                        ZhDpcTimerSpike ts = new ZhDpcTimerSpike();
                        ts.ExtraUs = ex;
                        ts.AtSec = atSec[i];
                        int pos = stallCount < 3 ? stallCount : 2;
                        if (stallCount < 3) stallCount++;
                        while (pos > 0 && topStalls[pos - 1].ExtraUs < ex)
                        {
                            topStalls[pos] = topStalls[pos - 1];
                            pos--;
                        }
                        topStalls[pos] = ts;
                    }
                }
                if (ex > 1000.0) res.Over1000++;
            }
            if (stallCount > 0)
            {
                ZhDpcTimerSpike[] trimmed = new ZhDpcTimerSpike[stallCount];
                for (int k = 0; k < stallCount; k++) trimmed[k] = topStalls[k];
                res.WorstStalls = trimmed;
            }
            res.P90ExtraUs = Quantile(vals, 0.90) - med;
            res.P99ExtraUs = Quantile(vals, 0.99) - med;
            res.P999ExtraUs = Quantile(vals, 0.999) - med;
            res.WorstExtraUs = vals[useN - 1] - med;
            return res;
        }

        static void Run(int seconds)
        {
            if (seconds < 1) seconds = 1;
            if (seconds > 3600) seconds = 3600;
            System.Runtime.GCLatencyMode prevGcMode = System.Runtime.GCSettings.LatencyMode;
            bool changedGcMode = false;
            IntPtr timer = IntPtr.Zero;
            bool beganPeriod = false;
            bool ecoQosDisabled = false;
            try
            {
                double timerResMs = 0.0;
                try
                {
                    uint tMax, tMin, tCur;
                    if (NtQueryTimerResolution(out tMax, out tMin, out tCur) == 0 && tCur > 0)
                        timerResMs = tCur / 10000.0;
                }
                catch { }
                SetThreadPriority(GetCurrentThread(), 15);
                try
                {
                    THREAD_POWER_THROTTLING_STATE pts = new THREAD_POWER_THROTTLING_STATE();
                    pts.Version = 1u;
                    pts.ControlMask = 1u; // THREAD_POWER_THROTTLING_EXECUTION_SPEED
                    pts.StateMask = 0u;   // HighQoS: opt out of Windows 11 background EcoQoS throttling while measuring
                    ecoQosDisabled = SetThreadInformation(GetCurrentThread(), 3, ref pts, (uint)Marshal.SizeOf(typeof(THREAD_POWER_THROTTLING_STATE)));
                }
                catch { }
                timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0x2, 0x1F0003);
                bool hiRes = timer != IntPtr.Zero;
                if (!hiRes)
                {
                    timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, 0x1F0003);
                    if (timer == IntPtr.Zero) return;
                    beganPeriod = (timeBeginPeriod(1) == 0);
                }
                long freq = Stopwatch.Frequency;
                int max = seconds * 1000 + 200;
                double[] late = new double[max];
                bool[] gc = new bool[max];
                double[] atSec = new double[max];
                try
                {
                    System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
                    changedGcMode = true;
                }
                catch { }
                // 1.25 ms sits mid-way between 0.500 ms / 0.507 ms / 1.000 ms clock ticks so custom
                // 0.500 ms timer resolution cannot cause a bimodal +500 us quantization split.
                long due = -12500L; // 1.25 ms
                // Discard 5 cold warm-up ticks (~6.25 ms) before anchoring WindowStartQpc so initial thread/timer
                // wake-up jitter never pollutes the first samples.
                for (int wu = 0; wu < 5 && !cancelFlag; wu++)
                {
                    if (!SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) break;
                    if (WaitForSingleObject(timer, 5000u) != 0u) break;
                }
                long first = Stopwatch.GetTimestamp();
                long stop = first + (long)seconds * freq;
                long lastEnd = first;
                int n = 0;
                while (n < max && !cancelFlag)
                {
                    int c0 = GC.CollectionCount(0);
                    int c1 = GC.CollectionCount(1);
                    int c2 = GC.CollectionCount(2);
                    long s = Stopwatch.GetTimestamp();
                    if (s >= stop) break;
                    if (!SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) break;
                    if (WaitForSingleObject(timer, 5000u) != 0u) break;
                    long e = Stopwatch.GetTimestamp();
                    late[n] = (e - s) * 1000000.0 / freq - 1250.0;
                    gc[n] = GC.CollectionCount(0) != c0 || GC.CollectionCount(1) != c1 || GC.CollectionCount(2) != c2;
                    atSec[n] = (s - first) / (double)freq;
                    lastEnd = e;
                    n++;
                }
                if (n > 0)
                {
                    Interlocked.Exchange(ref windowStartQpc, first);
                    Interlocked.Exchange(ref windowEndQpc, lastEnd);
                }

                ZhDpcTimerResult summary = Summarize(late, gc, atSec, n, hiRes, timerResMs);
                summary.EcoQosDisabled = ecoQosDisabled;
                LastResult = summary;
            }
            catch { }
            finally
            {
                if (ecoQosDisabled)
                {
                    try
                    {
                        THREAD_POWER_THROTTLING_STATE resetPts = new THREAD_POWER_THROTTLING_STATE();
                        resetPts.Version = 1u;
                        resetPts.ControlMask = 0u;
                        resetPts.StateMask = 0u;
                        SetThreadInformation(GetCurrentThread(), 3, ref resetPts, (uint)Marshal.SizeOf(typeof(THREAD_POWER_THROTTLING_STATE)));
                    }
                    catch { }
                }
                if (beganPeriod) { try { timeEndPeriod(1); } catch { } }
                if (timer != IntPtr.Zero) { try { CloseHandle(timer); } catch { } }
                if (changedGcMode)
                {
                    try { System.Runtime.GCSettings.LatencyMode = prevGcMode; }
                    catch { }
                }
                running = false;
            }
        }
    }

    public sealed class ZhDpcCpuRow
    {
        public int Cpu;
        public double DpcPct;
        public double IrqPct;
        public double IrqPerSec;
        public double DpcPerSec;
        public double SwitchesPerSec;
    }

    public sealed class ZhDpcSnap : IDisposable
    {
        [DllImport("ntdll.dll")]
        static extern int NtQuerySystemInformation(int infoClass, [Out] byte[] info, int length, out int returnLength);

        const int CpuSize = 48;
        const int IrqSize = 24;
        const int MaxCpus = 256;

        readonly byte[] cpuBuf = new byte[CpuSize * MaxCpus];
        readonly byte[] irqBuf = new byte[IrqSize * MaxCpus];
        int cpuLen, irqLen;
        public long Tick;
        public bool Ok;

        public ZhDpcSnap() { }

        public void Take()
        {
            Tick = Stopwatch.GetTimestamp();
            Ok = NtQuerySystemInformation(8, cpuBuf, cpuBuf.Length, out cpuLen) == 0
              && NtQuerySystemInformation(23, irqBuf, irqBuf.Length, out irqLen) == 0;
        }

        public void Dispose()
        {
            Ok = false;
        }

        public static ZhDpcCpuRow[] Diff(ZhDpcSnap a, ZhDpcSnap b)
        {
            if (a == null || b == null || !a.Ok || !b.Ok)
                return new ZhDpcCpuRow[0];
            int n = Math.Min(a.cpuLen / CpuSize, b.cpuLen / CpuSize);
            int nIrq = Math.Min(a.irqLen / IrqSize, b.irqLen / IrqSize);
            if (nIrq < n) n = nIrq;
            if (n > MaxCpus) n = MaxCpus;
            double secs = (b.Tick - a.Tick) / (double)Stopwatch.Frequency;
            if (n <= 0 || secs <= 0) return new ZhDpcCpuRow[0];
            ZhDpcCpuRow[] rows = new ZhDpcCpuRow[n];
            for (int c = 0; c < n; c++)
            {
                int p = c * CpuSize;
                int q = c * IrqSize;
                ZhDpcCpuRow r = new ZhDpcCpuRow();
                r.Cpu = c;
                r.DpcPct = (BitConverter.ToInt64(b.cpuBuf, p + 24) - BitConverter.ToInt64(a.cpuBuf, p + 24)) / (secs * 1e5);
                r.IrqPct = (BitConverter.ToInt64(b.cpuBuf, p + 32) - BitConverter.ToInt64(a.cpuBuf, p + 32)) / (secs * 1e5);
                r.IrqPerSec = unchecked(BitConverter.ToUInt32(b.cpuBuf, p + 40) - BitConverter.ToUInt32(a.cpuBuf, p + 40)) / secs;
                r.DpcPerSec = unchecked(BitConverter.ToUInt32(b.irqBuf, q + 4) - BitConverter.ToUInt32(a.irqBuf, q + 4)) / secs;
                r.SwitchesPerSec = unchecked(BitConverter.ToUInt32(b.irqBuf, q) - BitConverter.ToUInt32(a.irqBuf, q)) / secs;
                rows[c] = r;
            }
            return rows;
        }
    }

    public sealed class ZhDriverDpcRow
    {
        public string Kind;
        public string Driver;
        public double CallsPerSec;
        public double AvgUs;
        public double MaxUs;
        public double TotalUs;
        public int OverLimit;
        public int Over250;
        public int Over500;
        public int Over1000;
        public string TopCpus;
    }

    public sealed class ZhDpcSpikeRow
    {
        public double Us;
        public string Kind;
        public string Driver;
        public int Cpu;
        public double AtSec;
        public double PreemptedIsrUs;
        public double ExclusiveUs;
        public string PreemptedByDriver;
    }

    public sealed class ZhEtlParseResult
    {
        public bool Ok;
        public string Error;
        public double SpanSeconds;
        public int KernelImages;
        public int TotalEvents;
        public ZhDriverDpcRow[] TopDpc;
        public ZhDriverDpcRow[] TopIsr;
        public ZhDpcSpikeRow[] WorstSpikes;
        public ZhDpcSpikeRow HighestEvent;
        // Windowed: only the events inside the measured seconds were counted (see ZhDpcTimer.WindowStartQpc), and
        // SpanSeconds is their length. TraceSpanSeconds: the whole trace's, from its first event to its last.
        // WindowOffsetSec: seconds between WindowStartQpc and the effective ETL window start (0 when exact, -1 when unwindowed).
        public bool Windowed;
        public double TraceSpanSeconds;
        public double WindowOffsetSec;
        // ETW header loss counters (TRACE_LOGFILE_HEADER.EventsLost / BuffersLost) and in-window > 1.0 s outliers skipped
        public uint EventsLost;
        public uint BuffersLost;
        public int SkippedOver1s;
    }

    // Native C# port of etl_dpcisr.py: parses uncompressed 64-bit Windows kernel ETL traces in milliseconds.
    public static class ZhEtlDpcParser
    {
        struct Ev { public byte Kind; public byte Cpu; public ulong EndTs; public ulong StartTs; public ulong Routine; }
        struct Img { public ulong Base; public ulong Size; public string Name; }

        class Acc
        {
            public int Count;
            public double TotalUs;
            public double MaxUs;
            public int OverLim;
            public int Over250;
            public int Over500;
            public int Over1000;
            public int[] CpuCounts = new int[256];
        }

        static ushort U16(byte[] d, int o) { return (ushort)(d[o] | (d[o + 1] << 8)); }
        static uint U32(byte[] d, int o) { return (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24)); }
        static ulong U64(byte[] d, int o) { return (ulong)U32(d, o) | ((ulong)U32(d, o + 4) << 32); }

        static int HeaderLen(byte htype)
        {
            if (htype == 1 || htype == 2) return 32;
            if (htype == 3 || htype == 4) return 24;
            if (htype == 16 || htype == 17) return 16;
            return 0;
        }

        static bool ReadExact(Stream s, byte[] buf, int offset, int count)
        {
            int got = 0;
            while (got < count)
            {
                int r = s.Read(buf, offset + got, count - got);
                if (r <= 0) return false;
                got += r;
            }
            return true;
        }

        public static ZhEtlParseResult Parse(string etlPath)
        {
            return Parse(etlPath, 0L, 0L);
        }

        // windowStartQpc / windowEndQpc: the measured seconds as QueryPerformanceCounter values (ZhDpcTimer.WindowStartQpc
        // and WindowEndQpc). When the trace keeps QPC time stamps at this PC's QPC frequency and the window lies inside
        // it, only the DPCs and ISRs that start inside the window are counted, and spike times count from its start.
        // Otherwise, and with 0 / 0, the whole trace is counted.
        const int MaxEvents = 20000000;
        const int MaxImages = 16384;
        static readonly char[] PathSeps = new char[] { '\\', '/' };

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [StructLayout(LayoutKind.Sequential)]
        struct BY_HANDLE_FILE_INFORMATION_ETL
        {
            public uint dwFileAttributes;
            public uint ftCreationTimeLow, ftCreationTimeHigh;
            public uint ftLastAccessTimeLow, ftLastAccessTimeHigh;
            public uint ftLastWriteTimeLow, ftLastWriteTimeHigh;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh, nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh, nFileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION_ETL lpFileInformation);

        static FileStream OpenRegularEtlRead(string path)
        {
            SafeFileHandle h = CreateFileW(path, 0x80000000u, 0x00000001u | 0x00000002u, IntPtr.Zero, 3u, 0x00200000u | 0x08000000u, IntPtr.Zero);
            if (h.IsInvalid)
            {
                h.Dispose();
                return null;
            }
            BY_HANDLE_FILE_INFORMATION_ETL info;
            if (!GetFileInformationByHandle(h, out info) ||
                (info.dwFileAttributes & 0x00000400u) != 0 ||
                (info.dwFileAttributes & 0x00000010u) != 0)
            {
                h.Dispose();
                throw new UnauthorizedAccessException("Refused to open reparse point or directory trace file.");
            }
            try { return new FileStream(h, FileAccess.Read, 65536); }
            catch { h.Dispose(); throw; }
        }

        public static ZhEtlParseResult Parse(string etlPath, long windowStartQpc, long windowEndQpc)
        {
            ZhEtlParseResult res = new ZhEtlParseResult();
            res.TopDpc = new ZhDriverDpcRow[0];
            res.TopIsr = new ZhDriverDpcRow[0];
            res.WorstSpikes = new ZhDpcSpikeRow[0];
            try
            {
                if (string.IsNullOrWhiteSpace(etlPath) || !File.Exists(etlPath)) { res.Error = "Trace file not found."; return res; }
                List<Ev> events;
                Dictionary<ulong, Img> imgMap = new Dictionary<ulong, Img>();
                ulong freq = 0;
                uint clockType = 0;

                byte[] data = new byte[1048576];
                using (FileStream fs = OpenRegularEtlRead(etlPath))
                {
                    if (fs == null) { res.Error = "Trace file could not be opened."; return res; }
                    long fileLen = fs.Length;
                    int initCap = (int)Math.Min(524288L, Math.Max(65536L, fileLen / 96L));
                    events = new List<Ev>(initCap);
                    long pos = 0;
                    while (pos + 0x48 <= fileLen)
                    {
                        if (!ReadExact(fs, data, 0, 0x48)) break;
                        uint bsize = U32(data, 0);
                        if (bsize < 0x48 || pos + bsize > fileLen || bsize > 67108864u) break;
                        int bsizeInt = (int)bsize;
                        if (bsizeInt > data.Length)
                        {
                            byte[] bigger = new byte[bsizeInt];
                            Buffer.BlockCopy(data, 0, bigger, 0, 0x48);
                            data = bigger;
                        }
                        int rem = bsizeInt - 0x48;
                        if (rem > 0 && !ReadExact(fs, data, 0x48, rem)) break;
                        pos += bsizeInt;

                        byte cpu = data[0x28];
                        uint used = U32(data, 0x30);
                        int end = (int)Math.Min(used, bsize);
                        int p = 0x48;
                        while (p + 8 <= end)
                        {
                            byte htype = data[p + 2];
                            byte flags = data[p + 3];
                            if ((flags & 0xC0) != 0xC0) break;
                            int hdr = HeaderLen(htype);
                            int esize;
                            if (hdr > 0)
                            {
                                esize = U16(data, p + 4);
                                if (esize < hdr || p + esize > end) break;
                                byte etype = data[p + 6];
                                byte group = data[p + 7];
                                ulong ts = U64(data, p + (hdr == 16 ? 8 : 16));
                                int plOff = p + hdr;
                                int plLen = esize - hdr;

                                if (group == 0x0F && (etype == 0x44 || etype == 0x45 || etype == 0x42) && plLen >= 16)
                                {
                                    if (events.Count < MaxEvents)
                                    {
                                        Ev ev;
                                        ev.Kind = 0; // DPC
                                        ev.Cpu = cpu;
                                        ev.EndTs = ts;
                                        ev.StartTs = U64(data, plOff);
                                        ev.Routine = U64(data, plOff + 8);
                                        events.Add(ev);
                                    }
                                }
                                else if (group == 0x0F && (etype == 0x43 || etype == 0x32) && plLen >= 16)
                                {
                                    if (events.Count < MaxEvents)
                                    {
                                        Ev ev;
                                        ev.Kind = 1; // ISR
                                        ev.Cpu = cpu;
                                        ev.EndTs = ts;
                                        ev.StartTs = U64(data, plOff);
                                        ev.Routine = U64(data, plOff + 8);
                                        events.Add(ev);
                                    }
                                }
                                else if (((group == 20 && (etype == 2 || etype == 3 || etype == 4 || etype == 10)) || (group == 3 && etype == 10)) && plLen >= 58)
                                {
                                    ulong baseAddr = U64(data, plOff);
                                    ulong imgSize = U64(data, plOff + 8);
                                    if (baseAddr >= 0xFFFF800000000000UL && (imgMap.Count < MaxImages || imgMap.ContainsKey(baseAddr)))
                                    {
                                        int strOff = plOff + 56;
                                        int strMax = plLen - 56;
                                        int strBytes = 0;
                                        while (strBytes + 1 < strMax && (data[strOff + strBytes] != 0 || data[strOff + strBytes + 1] != 0))
                                            strBytes += 2;
                                        string full = Encoding.Unicode.GetString(data, strOff, strBytes);
                                        int slash = full.LastIndexOfAny(PathSeps);
                                        string leaf = slash >= 0 ? full.Substring(slash + 1) : full;
                                        if (!string.IsNullOrEmpty(leaf))
                                        {
                                            Img im; im.Base = baseAddr; im.Size = imgSize; im.Name = leaf;
                                            imgMap[baseAddr] = im;
                                        }
                                    }
                                }
                                else if (group == 0 && etype == 0 && plLen >= 264 && freq == 0)
                                {
                                    // TRACE_LOGFILE_HEADER x64 offsets: EventsLost (+48), PerfFreq (+256), ReservedFlags/ClockType (+272), BuffersLost (+276)
                                    if (plLen >= 52) res.EventsLost = U32(data, plOff + 48);
                                    freq = U64(data, plOff + 256);
                                    if (plLen >= 276) clockType = U32(data, plOff + 272);
                                    if (plLen >= 280) res.BuffersLost = U32(data, plOff + 276);
                                }
                            }
                            else
                            {
                                esize = U16(data, p);
                            }
                            if (esize < 8) break;
                            p += (esize + 7) & ~7;
                        }
                    }
                }

                res.KernelImages = imgMap.Count;
                res.TotalEvents = events.Count;
                if (events.Count == 0)
                {
                    res.Error = "No DPC/ISR events found in trace (the trace may be compressed or empty).";
                    return res;
                }
                if (freq < 1000000UL || freq > 10000000000UL) freq = 10000000UL;

                Img[] imgs = new Img[imgMap.Count];
                imgMap.Values.CopyTo(imgs, 0);
                Array.Sort(imgs, delegate(Img x, Img y) { return x.Base.CompareTo(y.Base); });
                ulong[] bases = new ulong[imgs.Length];
                for (int i = 0; i < imgs.Length; i++) bases[i] = imgs[i].Base;

                ulong firstTs = ulong.MaxValue, lastTs = 0;
                for (int i = 0; i < events.Count; i++)
                {
                    Ev ev = events[i];
                    if (ev.StartTs == 0 || ev.EndTs == 0 || ev.EndTs < ev.StartTs || (ev.EndTs - ev.StartTs) > freq) continue;
                    if (ev.EndTs < firstTs) firstTs = ev.EndTs;
                    if (ev.EndTs > lastTs) lastTs = ev.EndTs;
                }
                double span = (lastTs > firstTs) ? ((double)(lastTs - firstTs) / (double)freq) : 1.0;
                if (span <= 0) span = 1.0;
                res.TraceSpanSeconds = span;

                // The measured seconds, less the trace's first 0.25 s (its startup burst) where they overlap. A window
                // that doesn't lie mostly inside the trace means the clocks don't match: the whole trace is counted.
                ulong burstStep = freq / 4UL;
                ulong burstCut = (firstTs <= ulong.MaxValue - burstStep) ? (firstTs + burstStep) : ulong.MaxValue;
                ulong winStart = 0, winEnd = 0;
                bool windowed = false;
                if (clockType == 1 && freq == (ulong)Stopwatch.Frequency && lastTs > firstTs && windowStartQpc > 0 && windowEndQpc > windowStartQpc)
                {
                    ulong ws = (ulong)windowStartQpc, we = (ulong)windowEndQpc;
                    ulong lo = Math.Max(ws, burstCut), hi = Math.Min(we, lastTs);
                    if (hi > lo && (hi - lo) >= (we - ws) / 2)
                    {
                        winStart = lo;
                        winEnd = hi;
                        windowed = true;
                        span = (double)(hi - lo) / (double)freq;
                    }
                }
                if (!windowed && span > 0.25) span = Math.Max(0.001, span - 0.25);
                res.SpanSeconds = span;
                res.Windowed = windowed;
                res.WindowOffsetSec = windowed ? ((double)(winStart - (ulong)windowStartQpc) / (double)freq) : -1.0;

                int unknownSlot = imgs.Length;
                Acc[] dpcArr = new Acc[unknownSlot + 1];
                Acc[] isrArr = new Acc[unknownSlot + 1];
                List<ZhDpcSpikeRow> spikes = new List<ZhDpcSpikeRow>(11);
                List<ulong> spikeStarts = new List<ulong>(11);
                List<ulong> spikeEnds = new List<ulong>(11);
                double minSpikeUs = 0.0;
                ZhDpcSpikeRow highestEv = null;
                ulong highStart = 0, highEnd = 0;
                ulong[] rCacheKey = new ulong[256];
                int[] rCacheSlot = new int[256];
                for (int ci = 0; ci < 256; ci++) rCacheSlot[ci] = -1;
                int counted = 0;

                for (int i = 0; i < events.Count; i++)
                {
                    Ev ev = events[i];
                    if (ev.StartTs > 0 && ev.EndTs > ev.StartTs && (ev.EndTs - ev.StartTs) > freq && (ev.EndTs - ev.StartTs) <= freq * 600UL)
                    {
                        bool inWin = windowed
                            ? (ev.StartTs >= winStart && ev.StartTs <= winEnd)
                            : (ev.StartTs >= burstCut && ev.StartTs <= lastTs);
                        if (inWin) res.SkippedOver1s++;
                        continue;
                    }
                    if (ev.StartTs == 0 || ev.EndTs == 0 || ev.EndTs < ev.StartTs || (ev.EndTs - ev.StartTs) > freq) continue;
                    double us = (double)(ev.EndTs - ev.StartTs) * 1000000.0 / (double)freq;
                    if (us < 0 || us > 1000000.0) continue;
                    double atSec;
                    if (windowed)
                    {
                        if (ev.StartTs < winStart || ev.StartTs > winEnd) continue;
                        atSec = (double)(ev.StartTs - winStart) / (double)freq;
                    }
                    else
                    {
                        atSec = (ev.StartTs >= firstTs) ? ((double)(ev.StartTs - firstTs) / (double)freq) : 0.0;
                        if (atSec < 0.25) continue; // skip 0.25s trace startup burst
                    }
                    counted++;

                    int rHash = (int)((ev.Routine >> 4) ^ (ev.Routine >> 12)) & 255;
                    int slot;
                    if (rCacheSlot[rHash] >= 0 && rCacheKey[rHash] == ev.Routine)
                    {
                        slot = rCacheSlot[rHash];
                    }
                    else
                    {
                        slot = unknownSlot;
                        int idx = Array.BinarySearch(bases, ev.Routine);
                        if (idx < 0) idx = (~idx) - 1;
                        if (idx >= 0 && idx < imgs.Length && ev.Routine >= imgs[idx].Base && (ev.Routine - imgs[idx].Base) < imgs[idx].Size)
                            slot = idx;
                        rCacheKey[rHash] = ev.Routine;
                        rCacheSlot[rHash] = slot;
                    }

                    bool isIsr = (ev.Kind == 1);
                    Acc[] arr = isIsr ? isrArr : dpcArr;
                    Acc a = arr[slot];
                    if (a == null) { a = new Acc(); arr[slot] = a; }
                    a.Count++;
                    a.TotalUs += us;
                    if (us > a.MaxUs) a.MaxUs = us;
                    double lim = isIsr ? 25.0 : 100.0;
                    if (us > lim) a.OverLim++;
                    if (us > 250.0) a.Over250++;
                    if (us > 500.0) a.Over500++;
                    if (us > 1000.0) a.Over1000++;
                    a.CpuCounts[ev.Cpu]++;

                    if (highestEv == null || us > highestEv.Us)
                    {
                        string mod = (slot < imgs.Length) ? imgs[slot].Name : "unknown";
                        highestEv = new ZhDpcSpikeRow();
                        highestEv.Us = us;
                        highestEv.Kind = isIsr ? "ISR" : "DPC";
                        highestEv.Driver = mod;
                        highestEv.Cpu = ev.Cpu;
                        highestEv.AtSec = atSec;
                        highestEv.ExclusiveUs = us;
                        highestEv.PreemptedIsrUs = 0.0;
                        highestEv.PreemptedByDriver = "";
                        highStart = ev.StartTs;
                        highEnd = ev.EndTs;
                    }

                    if (us >= lim && (spikes.Count < 10 || us > minSpikeUs))
                    {
                        string mod = (slot < imgs.Length) ? imgs[slot].Name : "unknown";
                        ZhDpcSpikeRow sp = new ZhDpcSpikeRow();
                        sp.Us = us;
                        sp.Kind = isIsr ? "ISR" : "DPC";
                        sp.Driver = mod;
                        sp.Cpu = ev.Cpu;
                        sp.AtSec = atSec;
                        sp.ExclusiveUs = us;
                        sp.PreemptedIsrUs = 0.0;
                        sp.PreemptedByDriver = "";
                        int ins = spikes.Count;
                        while (ins > 0 && spikes[ins - 1].Us < us) ins--;
                        spikes.Insert(ins, sp);
                        spikeStarts.Insert(ins, ev.StartTs);
                        spikeEnds.Insert(ins, ev.EndTs);
                        if (spikes.Count > 10)
                        {
                            spikes.RemoveAt(10);
                            spikeStarts.RemoveAt(10);
                            spikeEnds.RemoveAt(10);
                        }
                        if (spikes.Count == 10) minSpikeUs = spikes[9].Us;
                    }
                }

                AnnotateNestedIsrPreemption(events, imgs, bases, freq, spikes, spikeStarts, spikeEnds, highestEv, highStart, highEnd);

                Dictionary<string, Acc> dpcStats = MergeAccByName(dpcArr, imgs);
                Dictionary<string, Acc> isrStats = MergeAccByName(isrArr, imgs);
                res.TopDpc = BuildRows("DPC", dpcStats, span, 100);
                res.TopIsr = BuildRows("ISR", isrStats, span, 100);
                res.WorstSpikes = spikes.ToArray();
                res.HighestEvent = highestEv;
                if (windowed) res.TotalEvents = counted;
                res.Ok = true;
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
            return res;
        }

        struct IsrHit { public ulong Start; public ulong End; public ulong Routine; }

        class DpcTarget
        {
            public ZhDpcSpikeRow Row;
            public int Cpu;
            public ulong StartTs;
            public ulong EndTs;
            public List<IsrHit> Hits;
        }

        static string ResolveDriver(Img[] imgs, ulong[] bases, ulong routine)
        {
            int idx = Array.BinarySearch(bases, routine);
            if (idx < 0) idx = (~idx) - 1;
            if (idx >= 0 && idx < imgs.Length && routine >= imgs[idx].Base && (routine - imgs[idx].Base) < imgs[idx].Size)
                return imgs[idx].Name;
            return "unknown";
        }

        // Checks whether any hardware ISR on the same CPU preempted the top DPC spikes (inclusive vs exclusive DPC time).
        // Merges overlapping ISR intervals so nested higher-IRQL ISRs are never double-counted.
        static void AnnotateNestedIsrPreemption(
            List<Ev> events, Img[] imgs, ulong[] bases, ulong freq,
            List<ZhDpcSpikeRow> spikes, List<ulong> spikeStarts, List<ulong> spikeEnds,
            ZhDpcSpikeRow highestEv, ulong highStart, ulong highEnd)
        {
            List<DpcTarget> targets = new List<DpcTarget>(11);
            for (int i = 0; i < spikes.Count; i++)
            {
                if (spikes[i].Kind == "DPC" && spikeEnds[i] > spikeStarts[i])
                {
                    DpcTarget t = new DpcTarget();
                    t.Row = spikes[i];
                    t.Cpu = spikes[i].Cpu;
                    t.StartTs = spikeStarts[i];
                    t.EndTs = spikeEnds[i];
                    targets.Add(t);
                }
            }
            if (highestEv != null && highestEv.Kind == "DPC" && highEnd > highStart)
            {
                DpcTarget t = new DpcTarget();
                t.Row = highestEv;
                t.Cpu = highestEv.Cpu;
                t.StartTs = highStart;
                t.EndTs = highEnd;
                targets.Add(t);
            }
            if (targets.Count == 0) return;

            bool[] cpuNeeded = new bool[256];
            ulong minStart = ulong.MaxValue;
            ulong maxEnd = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                DpcTarget t = targets[i];
                if (t.Cpu >= 0 && t.Cpu < 256) cpuNeeded[t.Cpu] = true;
                if (t.StartTs < minStart) minStart = t.StartTs;
                if (t.EndTs > maxEnd) maxEnd = t.EndTs;
            }

            for (int i = 0; i < events.Count; i++)
            {
                Ev ev = events[i];
                if (ev.Kind != 1 || !cpuNeeded[ev.Cpu]) continue;
                if (ev.StartTs == 0 || ev.EndTs <= ev.StartTs || (ev.EndTs - ev.StartTs) > freq) continue;
                if (ev.EndTs <= minStart || ev.StartTs >= maxEnd) continue;
                for (int j = 0; j < targets.Count; j++)
                {
                    DpcTarget t = targets[j];
                    if (ev.Cpu != t.Cpu || ev.StartTs >= t.EndTs || ev.EndTs <= t.StartTs) continue;
                    ulong ovS = ev.StartTs > t.StartTs ? ev.StartTs : t.StartTs;
                    ulong ovE = ev.EndTs < t.EndTs ? ev.EndTs : t.EndTs;
                    if (ovE > ovS)
                    {
                        if (t.Hits == null) t.Hits = new List<IsrHit>(4);
                        IsrHit h; h.Start = ovS; h.End = ovE; h.Routine = ev.Routine;
                        t.Hits.Add(h);
                    }
                }
            }

            for (int i = 0; i < targets.Count; i++)
            {
                DpcTarget t = targets[i];
                if (t.Hits == null || t.Hits.Count == 0) continue;
                t.Hits.Sort(delegate(IsrHit a, IsrHit b)
                {
                    int c = a.Start.CompareTo(b.Start);
                    return c != 0 ? c : b.End.CompareTo(a.End);
                });
                ulong mergedTicks = 0;
                ulong curS = t.Hits[0].Start;
                ulong curE = t.Hits[0].End;
                for (int k = 1; k < t.Hits.Count; k++)
                {
                    IsrHit h = t.Hits[k];
                    if (h.Start <= curE)
                    {
                        if (h.End > curE) curE = h.End;
                    }
                    else
                    {
                        mergedTicks += (curE - curS);
                        curS = h.Start;
                        curE = h.End;
                    }
                }
                mergedTicks += (curE - curS);

                double preemptUs = (double)mergedTicks * 1000000.0 / (double)freq;
                if (preemptUs > t.Row.Us) preemptUs = t.Row.Us;

                Dictionary<string, ulong> drvTicks = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
                int hitCount = t.Hits.Count;
                if (hitCount <= 128)
                {
                    // Coordinate-compressed sweep: credit each elementary slice solely to the innermost active ISR
                    // (latest Start, breaking ties by earliest End) so nested higher-IRQL ISRs are never double-counted.
                    ulong[] pts = new ulong[hitCount * 2];
                    for (int k = 0; k < hitCount; k++)
                    {
                        pts[k * 2] = t.Hits[k].Start;
                        pts[k * 2 + 1] = t.Hits[k].End;
                    }
                    Array.Sort(pts);
                    for (int m = 0; m + 1 < pts.Length; m++)
                    {
                        ulong segS = pts[m];
                        ulong segE = pts[m + 1];
                        if (segE <= segS) continue;
                        int innerIdx = -1;
                        for (int k = 0; k < hitCount; k++)
                        {
                            IsrHit hk = t.Hits[k];
                            if (hk.Start <= segS && hk.End >= segE)
                            {
                                if (innerIdx < 0 ||
                                    hk.Start > t.Hits[innerIdx].Start ||
                                    (hk.Start == t.Hits[innerIdx].Start && hk.End < t.Hits[innerIdx].End))
                                {
                                    innerIdx = k;
                                }
                            }
                        }
                        if (innerIdx >= 0)
                        {
                            string drv = ResolveDriver(imgs, bases, t.Hits[innerIdx].Routine);
                            ulong segLen = segE - segS;
                            ulong prev;
                            drvTicks[drv] = drvTicks.TryGetValue(drv, out prev) ? (prev + segLen) : segLen;
                        }
                    }
                }
                else
                {
                    for (int k = 0; k < hitCount; k++)
                    {
                        string drv = ResolveDriver(imgs, bases, t.Hits[k].Routine);
                        ulong dt = t.Hits[k].End - t.Hits[k].Start;
                        ulong prev;
                        drvTicks[drv] = drvTicks.TryGetValue(drv, out prev) ? (prev + dt) : dt;
                    }
                }
                string bestDrv = "";
                ulong bestTicks = 0;
                foreach (KeyValuePair<string, ulong> kv in drvTicks)
                {
                    if (kv.Value > bestTicks || (kv.Value == bestTicks && string.CompareOrdinal(kv.Key, bestDrv) < 0))
                    {
                        bestTicks = kv.Value;
                        bestDrv = kv.Key;
                    }
                }

                t.Row.PreemptedIsrUs = preemptUs;
                t.Row.ExclusiveUs = Math.Max(0.0, t.Row.Us - preemptUs);
                t.Row.PreemptedByDriver = bestDrv;
            }
        }

        static Dictionary<string, Acc> MergeAccByName(Acc[] arr, Img[] imgs)
        {
            Dictionary<string, Acc> map = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < arr.Length; i++)
            {
                Acc src = arr[i];
                if (src == null || src.Count == 0) continue;
                string name = (i < imgs.Length) ? imgs[i].Name : "unknown";
                Acc dst;
                if (!map.TryGetValue(name, out dst))
                {
                    map[name] = src;
                }
                else
                {
                    dst.Count += src.Count;
                    dst.TotalUs += src.TotalUs;
                    if (src.MaxUs > dst.MaxUs) dst.MaxUs = src.MaxUs;
                    dst.OverLim += src.OverLim;
                    dst.Over250 += src.Over250;
                    dst.Over500 += src.Over500;
                    dst.Over1000 += src.Over1000;
                    for (int c = 0; c < 256; c++) dst.CpuCounts[c] += src.CpuCounts[c];
                }
            }
            return map;
        }

        static readonly HashSet<string> WatchedDrivers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "nvlddmkm.sys", "amdkmdag.sys", "amdkmdap.sys", "atikmdag.sys",
            "igdkmdn64.sys", "igdkmd64.sys", "igdkmdnd64.sys", "dxgkrnl.sys",
            "usbxhci.sys", "iusb3xhc.sys", "nusb3xhc.sys", "rusb3xhc.sys",
            "asmtxhci.sys", "amdxhc.sys", "amdusb30.sys", "etronxhci.sys",
            "flxhci.sys", "flxhcic.sys", "xhcdrv.sys", "tixhci.sys"
        };

        static ZhDriverDpcRow[] BuildRows(string kind, Dictionary<string, Acc> map, double span, int limit)
        {
            List<KeyValuePair<string, Acc>> list = new List<KeyValuePair<string, Acc>>(map);
            list.Sort(delegate(KeyValuePair<string, Acc> x, KeyValuePair<string, Acc> y) { return y.Value.TotalUs.CompareTo(x.Value.TotalUs); });
            List<ZhDriverDpcRow> outList = new List<ZhDriverDpcRow>(Math.Min(limit, list.Count) + 4);
            for (int i = 0; i < list.Count; i++)
            {
                string drv = list[i].Key;
                Acc a = list[i].Value;
                if (i >= limit && a.MaxUs < 250.0 && !WatchedDrivers.Contains(drv)) continue;
                List<KeyValuePair<int, int>> cList = new List<KeyValuePair<int, int>>();
                for (int c = 0; c < 256; c++)
                {
                    if (a.CpuCounts[c] > 0) cList.Add(new KeyValuePair<int, int>(c, a.CpuCounts[c]));
                }
                cList.Sort(delegate(KeyValuePair<int, int> x, KeyValuePair<int, int> y) { return y.Value.CompareTo(x.Value); });
                List<string> cParts = new List<string>();
                for (int j = 0; j < Math.Min(3, cList.Count); j++)
                    cParts.Add(string.Format(CultureInfo.InvariantCulture, "CPU{0}:{1}%", cList[j].Key, (int)Math.Round(100.0 * cList[j].Value / a.Count)));
                ZhDriverDpcRow r = new ZhDriverDpcRow();
                r.Kind = kind;
                r.Driver = drv;
                r.CallsPerSec = a.Count / span;
                r.AvgUs = a.TotalUs / a.Count;
                r.MaxUs = a.MaxUs;
                r.TotalUs = a.TotalUs;
                r.OverLimit = a.OverLim;
                r.Over250 = a.Over250;
                r.Over500 = a.Over500;
                r.Over1000 = a.Over1000;
                r.TopCpus = string.Join(", ", cParts.ToArray());
                outList.Add(r);
            }
            return outList.ToArray();
        }
    }
}

// --- 7. SecNative (Handle-safe ACLs, Registry REG_LINK checks, Admin ownership checks, Handle-safe Cache Cleaner, 8.3 Expansion) ---
namespace ZeroHook
{
    public sealed class CacheCleanResult
    {
        public int DeletedFiles;
        public long FreedBytes;
        public int SkippedFiles;
        public int SkippedUnsafe;
        public bool AbortedRootUnsafe;
    }

    public static class SecNative
    {
        const uint FILE_READ_ATTRIBUTES = 0x00000080u;
        const uint FILE_WRITE_ATTRIBUTES = 0x00000100u;
        const uint DELETE = 0x00010000u;
        const uint READ_CONTROL = 0x00020000u;
        const uint WRITE_DAC = 0x00040000u;
        const uint FILE_SHARE_ALL = 0x00000001u | 0x00000002u | 0x00000004u;
        const uint OPEN_EXISTING = 3u;
        const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000u;
        const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000u;
        const uint FILE_ATTRIBUTE_READONLY = 0x00000001u;
        const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010u;
        const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400u;
        const uint REG_OPTION_OPEN_LINK = 0x00000008u;
        const uint KEY_QUERY_VALUE = 0x0001u;
        const uint KEY_WOW64_64KEY = 0x0100u;
        const uint REG_LINK = 6u;
        const uint TOKEN_ADJUST_PRIVILEGES = 0x0020u;
        const uint TOKEN_QUERY = 0x0008u;
        const uint SE_PRIVILEGE_ENABLED = 0x00000002u;
        const int DENY_READ_EXEC_MASK = 0x000200A9;

        static readonly UIntPtr HKEY_CURRENT_USER = new UIntPtr(0x80000001u);
        static readonly UIntPtr HKEY_LOCAL_MACHINE = new UIntPtr(0x80000002u);
        static readonly UIntPtr HKEY_USERS = new UIntPtr(0x80000003u);
        static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public uint ftCreationTimeLow, ftCreationTimeHigh;
            public uint ftLastAccessTimeLow, ftLastAccessTimeHigh;
            public uint ftLastWriteTimeLow, ftLastWriteTimeHigh;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh, nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh, nFileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FILE_BASIC_INFO
        {
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public long ChangeTime;
            public uint FileAttributes;
            public uint Padding;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FILE_DISPOSITION_INFO
        {
            public byte DeleteFile;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public uint ftCreationTimeLow, ftCreationTimeHigh;
            public uint ftLastAccessTimeLow, ftLastAccessTimeHigh;
            public uint ftLastWriteTimeLow, ftLastWriteTimeHigh;
            public uint nFileSizeHigh, nFileSizeLow;
            public uint dwReserved0, dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int fileInformationClass, ref FILE_BASIC_INFO info, uint bufferSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int fileInformationClass, ref FILE_DISPOSITION_INFO info, uint bufferSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileExW(string lpFileName, int fInfoLevelId, out WIN32_FIND_DATAW lpFindFileData, int fSearchOp, IntPtr lpSearchFilter, uint dwAdditionalFlags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool FindClose(IntPtr hFindFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool ImpersonateSelf(int ImpersonationLevel);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool RevertToSelf();

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenThreadToken(IntPtr threadHandle, uint desiredAccess, bool openAsSelf, out IntPtr tokenHandle);

        const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFFu;
        const uint IO_REPARSE_TAG_CLOUD = 0x9000001Au;
        const uint IO_REPARSE_TAG_CLOUD_MASK = 0x0000F000u;
        static readonly object _privSync = new object();

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegOpenKeyExW(UIntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[] lpData, ref uint lpcbData);

        [DllImport("advapi32.dll")]
        static extern int RegCloseKey(IntPtr hKey);

        [DllImport("advapi32.dll")]
        static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo, out IntPtr ppsidOwner, IntPtr ppsidGroup, out IntPtr ppDacl, IntPtr ppSacl, out IntPtr ppSecurityDescriptor);

        [DllImport("advapi32.dll")]
        static extern uint GetSecurityDescriptorLength(IntPtr pSecurityDescriptor);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool LookupPrivilegeValueW(string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, uint bufferLength, out TOKEN_PRIVILEGES previousState, out uint returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

        sealed class HandleAccessRule : AccessRule
        {
            public HandleAccessRule(IdentityReference identity, int accessMask, bool isInherited, InheritanceFlags inheritanceFlags, PropagationFlags propagationFlags, AccessControlType type)
                : base(identity, accessMask, isInherited, inheritanceFlags, propagationFlags, type) { }
        }

        sealed class HandleFileSecurity : NativeObjectSecurity
        {
            public HandleFileSecurity(SafeFileHandle handle)
                : base(false, ResourceType.FileObject, handle, AccessControlSections.Access) { }

            public override Type AccessRightType { get { return typeof(FileSystemRights); } }
            public override Type AccessRuleType { get { return typeof(HandleAccessRule); } }
            public override Type AuditRuleType { get { return typeof(FileSystemAuditRule); } }

            public override AccessRule AccessRuleFactory(IdentityReference identityReference, int accessMask, bool isInherited, InheritanceFlags inheritanceFlags, PropagationFlags propagationFlags, AccessControlType type)
            {
                return new HandleAccessRule(identityReference, accessMask, isInherited, inheritanceFlags, propagationFlags, type);
            }

            public override AuditRule AuditRuleFactory(IdentityReference identityReference, int accessMask, bool isInherited, InheritanceFlags inheritanceFlags, PropagationFlags propagationFlags, AuditFlags flags)
            {
                return new FileSystemAuditRule(identityReference, (FileSystemRights)accessMask, inheritanceFlags, propagationFlags, flags);
            }

            public bool ApplyOrRestoreDeny(SafeFileHandle handle, bool applyDeny, bool interactiveOnly)
            {
                SecurityIdentifier worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                SecurityIdentifier interSid = new SecurityIdentifier(WellKnownSidType.InteractiveSid, null);
                if (applyDeny)
                {
                    if (interactiveOnly)
                    {
                        foreach (AccessRule r in GetAccessRules(true, false, typeof(SecurityIdentifier)))
                        {
                            if (r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Value == "S-1-1-0")
                            {
                                RemoveAccessRuleSpecific(r);
                            }
                        }
                        SetAccessRule(new HandleAccessRule(interSid, DENY_READ_EXEC_MASK, false, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
                    }
                    else
                    {
                        foreach (AccessRule r in GetAccessRules(true, false, typeof(SecurityIdentifier)))
                        {
                            if (r.AccessControlType == AccessControlType.Deny && r.IdentityReference.Value == "S-1-5-4")
                            {
                                RemoveAccessRuleSpecific(r);
                            }
                        }
                        SetAccessRule(new HandleAccessRule(worldSid, DENY_READ_EXEC_MASK, false, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
                    }
                    Persist(handle, AccessControlSections.Access);
                    return true;
                }
                else
                {
                    bool removed = false;
                    foreach (AccessRule r in GetAccessRules(true, false, typeof(SecurityIdentifier)))
                    {
                        if (r.AccessControlType == AccessControlType.Deny)
                        {
                            string sidVal = r.IdentityReference.Value;
                            if (sidVal == "S-1-1-0" || sidVal == "S-1-5-4")
                            {
                                RemoveAccessRuleSpecific(r);
                                removed = true;
                            }
                        }
                    }
                    if (removed) Persist(handle, AccessControlSections.Access);
                    return removed;
                }
            }
        }

        static bool IsLocalDrivePath(string p)
        {
            if (string.IsNullOrWhiteSpace(p) || p.Length < 3) return false;
            if (p.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            char c = p[0];
            return ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) && p[1] == ':' && p[2] == '\\';
        }

        static string ToExtendedPath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return fullPath;
            if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)) return fullPath;
            return @"\\?\" + fullPath;
        }

        static string GetFinalPathClean(SafeFileHandle handle)
        {
            return GetFinalPathClean(handle, new StringBuilder(1024));
        }

        static string GetFinalPathClean(SafeFileHandle handle, StringBuilder sb)
        {
            sb.Clear();
            uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
            if (len == 0) return "";
            if (len >= (uint)sb.Capacity)
            {
                if (len > 32768u) return "";
                sb.Clear();
                sb.EnsureCapacity((int)len + 2);
                len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, 0);
                if (len == 0 || len >= (uint)sb.Capacity) return "";
            }
            string s = sb.ToString();
            if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + s.Substring(8);
            if (s.StartsWith(@"\\?\", StringComparison.Ordinal)) return s.Substring(4);
            return s;
        }

        static bool IsAdminOrSystemSid(string sid)
        {
            if (string.IsNullOrEmpty(sid)) return false;
            return sid == "S-1-5-32-544" ||
                   sid == "S-1-5-18" ||
                   sid == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        }

        static bool IsCloudPlaceholderTag(uint tag)
        {
            return (tag & ~IO_REPARSE_TAG_CLOUD_MASK) == IO_REPARSE_TAG_CLOUD;
        }

        static bool TryGetReparseTag(string fullPath, out uint tag)
        {
            tag = 0;
            if (string.IsNullOrEmpty(fullPath)) return false;
            string trimmed = fullPath.TrimEnd('\\');
            if (trimmed.Length <= 3) return false;
            WIN32_FIND_DATAW fd;
            IntPtr fh = FindFirstFileExW(ToExtendedPath(trimmed), 1, out fd, 0, IntPtr.Zero, 0);
            if (fh == IntPtr.Zero || fh == new IntPtr(-1)) return false;
            try
            {
                if ((fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0) return false;
                tag = fd.dwReserved0;
                return true;
            }
            finally
            {
                FindClose(fh);
            }
        }

        static bool IsSafeCloudReparsePath(string fullPath, SafeFileHandle existingHandle)
        {
            uint tag;
            if (!TryGetReparseTag(fullPath, out tag) || !IsCloudPlaceholderTag(tag)) return false;
            string expected = ExpandShortPath(fullPath).TrimEnd('\\');
            if (existingHandle != null && !existingHandle.IsInvalid)
            {
                string fin = GetFinalPathClean(existingHandle).TrimEnd('\\');
                return !string.IsNullOrEmpty(fin) && string.Equals(fin, expected, StringComparison.OrdinalIgnoreCase);
            }
            using (SafeFileHandle h = CreateFileW(
                ToExtendedPath(fullPath),
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_ALL,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                string fin = GetFinalPathClean(h).TrimEnd('\\');
                return !string.IsNullOrEmpty(fin) && string.Equals(fin, expected, StringComparison.OrdinalIgnoreCase);
            }
        }

        // Returns true if path is a symlink, junction, mount point, unknown reparse point, or fails access check.
        // Returns false for non-existent paths, normal files/dirs, and in-place OneDrive cloud tags whose final path matches.
        public static bool IsUnsafeReparsePoint(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); } catch { return true; }
            if (!IsLocalDrivePath(full)) return true;
            uint attrs = GetFileAttributesW(ToExtendedPath(full));
            if (attrs == INVALID_FILE_ATTRIBUTES)
            {
                int err = Marshal.GetLastWin32Error();
                return !(err == 2 || err == 3);
            }
            if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0) return false;
            return !IsSafeCloudReparsePath(full, null);
        }

        public static bool HasUnsafeReparsePointInChain(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                string cur = Path.GetFullPath(path).TrimEnd('\\');
                while (cur.Length > 3)
                {
                    if (IsUnsafeReparsePoint(cur)) return true;
                    string par = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(par) || string.Equals(par, cur, StringComparison.OrdinalIgnoreCase)) break;
                    cur = par;
                }
                return false;
            }
            catch { return true; }
        }

        static bool TryEnablePrivilegeOnToken(IntPtr hToken, string privName, out TOKEN_PRIVILEGES prevState)
        {
            prevState = new TOKEN_PRIVILEGES();
            if (hToken == IntPtr.Zero) return false;
            try
            {
                LUID luid;
                if (!LookupPrivilegeValueW(null, privName, out luid)) return false;
                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1u;
                tp.Luid = luid;
                tp.Attributes = SE_PRIVILEGE_ENABLED;
                uint retLen = 0;
                return AdjustTokenPrivileges(hToken, false, ref tp, (uint)Marshal.SizeOf(typeof(TOKEN_PRIVILEGES)), out prevState, out retLen) &&
                       Marshal.GetLastWin32Error() == 0;
            }
            catch
            {
                return false;
            }
        }

        static bool TryEnablePrivilege(string privName, out IntPtr hToken, out TOKEN_PRIVILEGES prevState)
        {
            hToken = IntPtr.Zero;
            prevState = new TOKEN_PRIVILEGES();
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
                    return false;
                if (!TryEnablePrivilegeOnToken(hToken, privName, out prevState))
                {
                    CloseHandle(hToken);
                    hToken = IntPtr.Zero;
                    return false;
                }
                return true;
            }
            catch
            {
                if (hToken != IntPtr.Zero) { CloseHandle(hToken); hToken = IntPtr.Zero; }
                return false;
            }
        }

        static void RestorePrivilege(IntPtr hToken, TOKEN_PRIVILEGES prevState)
        {
            if (hToken == IntPtr.Zero) return;
            try
            {
                if (prevState.PrivilegeCount > 0u)
                    AdjustTokenPrivileges(hToken, false, ref prevState, 0u, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }
            finally
            {
                CloseHandle(hToken);
            }
        }

        // Walks every existing prefix component of subKeyPath with REG_OPTION_OPEN_LINK and returns true if any
        // component is a REG_LINK registry symbolic link (or if input/access fails closed).
        public static bool HasRegistrySymLink(string hiveName, string subKeyPath)
        {
            if (string.IsNullOrWhiteSpace(hiveName) || string.IsNullOrWhiteSpace(subKeyPath)) return true;
            if (subKeyPath.IndexOf('\0') >= 0 || subKeyPath.Contains("..")) return true;
            UIntPtr root;
            string h = hiveName.Trim().TrimEnd(':').ToUpperInvariant();
            if (h == "HKCU" || h == "HKEY_CURRENT_USER") root = HKEY_CURRENT_USER;
            else if (h == "HKU" || h == "HKEY_USERS") root = HKEY_USERS;
            else if (h == "HKLM" || h == "HKEY_LOCAL_MACHINE") root = HKEY_LOCAL_MACHINE;
            else return true;

            string[] parts = subKeyPath.Trim('\\').Split(new char[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return false;
            StringBuilder cur = new StringBuilder(subKeyPath.Length);
            bool isHkcu = (h == "HKCU" || h == "HKEY_CURRENT_USER");
            bool isHku = (h == "HKU" || h == "HKEY_USERS");
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) cur.Append('\\');
                cur.Append(parts[i]);
                bool isBuiltInClassesLink =
                    (isHkcu && i == 1 &&
                     string.Equals(parts[0], "Software", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(parts[1], "Classes", StringComparison.OrdinalIgnoreCase)) ||
                    (isHku && i == 2 &&
                     parts[0].StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(parts[1], "Software", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(parts[2], "Classes", StringComparison.OrdinalIgnoreCase));
                IntPtr hKey = IntPtr.Zero;
                int rc = RegOpenKeyExW(root, cur.ToString(), REG_OPTION_OPEN_LINK, KEY_QUERY_VALUE | KEY_WOW64_64KEY, out hKey);
                if (rc == 2 || rc == 3) return false; // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND
                if (rc == 5 && isBuiltInClassesLink) continue; // Kernel-protected Windows Software\Classes -> <SID>_Classes link
                if (rc != 0 || hKey == IntPtr.Zero) return true; // fail closed on access denied or error
                try
                {
                    uint valType = 0, cbData = 0;
                    int qrc = RegQueryValueExW(hKey, "SymbolicLinkValue", IntPtr.Zero, out valType, null, ref cbData);
                    if ((qrc == 0 || qrc == 234) && valType == REG_LINK)
                    {
                        if (!isBuiltInClassesLink) return true;
                        // Windows' own HKCU\Software\Classes / HKU\<SID>\Software\Classes is a REG_LINK to \Registry\User\<SID>_Classes;
                        // verify the target strictly stays inside that user's _Classes hive and never redirects to HKLM or another hive.
                        if (cbData == 0 || cbData > 2048u) return true;
                        byte[] buf = new byte[cbData];
                        uint cbRead = cbData;
                        if (RegQueryValueExW(hKey, "SymbolicLinkValue", IntPtr.Zero, out valType, buf, ref cbRead) != 0 || valType != REG_LINK)
                            return true;
                        string linkTarget = Encoding.Unicode.GetString(buf, 0, (int)cbRead).TrimEnd('\0');
                        if (isHku)
                        {
                            string expected = @"\Registry\User\" + parts[0] + "_Classes";
                            if (!string.Equals(linkTarget, expected, StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        else
                        {
                            string curSid = null;
                            try { using (WindowsIdentity wi = WindowsIdentity.GetCurrent()) { if (wi != null && wi.User != null) curSid = wi.User.Value; } } catch { }
                            if (!string.IsNullOrEmpty(curSid))
                            {
                                string expected = @"\Registry\User\" + curSid + "_Classes";
                                if (!string.Equals(linkTarget, expected, StringComparison.OrdinalIgnoreCase)) return true;
                            }
                            else if (!linkTarget.StartsWith(@"\Registry\User\S-1-", StringComparison.OrdinalIgnoreCase) ||
                                !linkTarget.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase) ||
                                linkTarget.IndexOf('\\', @"\Registry\User\".Length) >= 0)
                            {
                                return true;
                            }
                        }
                    }
                }
                finally
                {
                    RegCloseKey(hKey);
                }
            }
            return false;
        }

        // Returns true ONLY when path is not a reparse point, its Owner is Administrators/SYSTEM/TrustedInstaller,
        // and its DACL grants no write/modify/take-ownership rights to any non-admin principal.
        public static bool TestPathAdminOwnedOnly(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); } catch { return false; }
            if (!IsLocalDrivePath(full)) return false;
            try
            {
                using (SafeFileHandle h = CreateFileW(
                    ToExtendedPath(full),
                    READ_CONTROL | FILE_READ_ATTRIBUTES,
                    FILE_SHARE_ALL,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;
                    BY_HANDLE_FILE_INFORMATION fi;
                    if (!GetFileInformationByHandle(h, out fi)) return false;
                    if ((fi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0) return false;
                    string finalPath = GetFinalPathClean(h).TrimEnd('\\');
                    string expectedFull = ExpandShortPath(full).TrimEnd('\\');
                    if (string.IsNullOrEmpty(finalPath) || !string.Equals(finalPath, expectedFull, StringComparison.OrdinalIgnoreCase))
                        return false;
                    IntPtr pOwner, pDacl, pSd;
                    uint rc = GetSecurityInfo(h, 1, 1u | 4u, out pOwner, IntPtr.Zero, out pDacl, IntPtr.Zero, out pSd);
                    if (rc != 0 || pSd == IntPtr.Zero) return false;
                    byte[] sdBytes;
                    try
                    {
                        uint len = GetSecurityDescriptorLength(pSd);
                        if (len == 0 || len > 1048576u) return false;
                        sdBytes = new byte[len];
                        Marshal.Copy(pSd, sdBytes, 0, (int)len);
                    }
                    finally
                    {
                        LocalFree(pSd);
                    }
                    RawSecurityDescriptor rsd = new RawSecurityDescriptor(sdBytes, 0);
                    if (rsd.Owner == null || !IsAdminOrSystemSid(rsd.Owner.Value)) return false;
                    if (rsd.DiscretionaryAcl == null) return false;
                    const int WriteBits = 0x00000002 | 0x00000004 | 0x00000010 | 0x00000040 | 0x00000100 |
                                          0x00010000 | 0x00040000 | 0x00080000 | 0x10000000 | 0x40000000;
                    for (int i = 0; i < rsd.DiscretionaryAcl.Count; i++)
                    {
                        GenericAce ace = rsd.DiscretionaryAcl[i];
                        if (ace.AceType == AceType.AccessAllowed || ace.AceType == AceType.AccessAllowedObject ||
                            ace.AceType == AceType.AccessAllowedCallback || ace.AceType == AceType.AccessAllowedCallbackObject)
                        {
                            KnownAce ka = ace as KnownAce;
                            if (ka == null || ka.SecurityIdentifier == null) return false;
                            // Standard Windows admin directories (Program Files, System32) carry an InheritOnly
                            // CREATOR OWNER (S-1-3-0) GenericAll ACE that grants no direct access to this object.
                            if ((ace.AceFlags & AceFlags.InheritOnly) != 0 && ka.SecurityIdentifier.Value == "S-1-3-0")
                                continue;
                            if (!IsAdminOrSystemSid(ka.SecurityIdentifier.Value) && (ka.AccessMask & WriteBits) != 0)
                                return false;
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        // Verifies on an open FILE_FLAG_OPEN_REPARSE_POINT handle that path is a regular non-reparse file,
        // optionally single-link, whose canonical final path matches fullPath (and expectedRootPrefix if provided).
        public static bool CheckFileSafeHandle(string path, string expectedRootPrefix, bool requireSingleLink)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string full;
            try { full = Path.GetFullPath(path); } catch { return false; }
            if (!IsLocalDrivePath(full)) return false;
            try
            {
                using (SafeFileHandle h = CreateFileW(
                    ToExtendedPath(full),
                    FILE_READ_ATTRIBUTES,
                    FILE_SHARE_ALL,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OPEN_REPARSE_POINT,
                    IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;
                    BY_HANDLE_FILE_INFORMATION fi;
                    if (!GetFileInformationByHandle(h, out fi)) return false;
                    if ((fi.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) return false;
                    if ((fi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0 && !IsSafeCloudReparsePath(full, h)) return false;
                    if (requireSingleLink && fi.nNumberOfLinks > 1u) return false;
                    string finalPath = GetFinalPathClean(h);
                    string expectedFull = ExpandShortPath(full);
                    if (string.IsNullOrEmpty(finalPath)) return false;
                    if (!string.Equals(finalPath, expectedFull, StringComparison.OrdinalIgnoreCase)) return false;
                    if (!string.IsNullOrWhiteSpace(expectedRootPrefix))
                    {
                        string root = ExpandShortPath(expectedRootPrefix).TrimEnd('\\') + "\\";
                        if (!finalPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        static bool IsProtectedRootRedirect(string finalPath, string expectedFull)
        {
            string[] roots = new string[] {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            };
            for (int i = 0; i < roots.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(roots[i])) continue;
                string r = roots[i].TrimEnd('\\') + "\\";
                if (finalPath.StartsWith(r, StringComparison.OrdinalIgnoreCase) &&
                    !expectedFull.StartsWith(r, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // Opens the target DLL with FILE_FLAG_OPEN_REPARSE_POINT, validates handle attributes/link-count/final path,
        // and applies or removes ZeroHook's Deny ReadAndExecute ACE directly on that open handle (zero TOCTOU).
        public static bool ApplyOrRestoreDenyReadExecHandle(
            string path, bool applyDeny, bool interactiveOnly, bool requireSingleLink, bool requireExactFinalPath)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Empty DLL path.");
            string full = Path.GetFullPath(path);
            if (!IsLocalDrivePath(full)) throw new UnauthorizedAccessException("Refused non-local DLL path: " + path);
            string expectedFull = ExpandShortPath(full);

            bool impersonated = false;
            IntPtr threadToken = IntPtr.Zero;
            bool lockTaken = false;
            IntPtr procToken = IntPtr.Zero;
            TOKEN_PRIVILEGES prevBackup = new TOKEN_PRIVILEGES();
            bool backupEnabled = false;
            TOKEN_PRIVILEGES prevRestore = new TOKEN_PRIVILEGES();
            bool restoreEnabled = false;
            try
            {
                SafeFileHandle h = CreateFileW(
                    ToExtendedPath(full),
                    READ_CONTROL | WRITE_DAC | FILE_READ_ATTRIBUTES,
                    FILE_SHARE_ALL,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero);
                int openErr = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                if (h.IsInvalid && openErr == 5)
                {
                    h.Dispose();
                    // Prefer thread-scoped impersonation token so SeBackupPrivilege/SeRestorePrivilege never mutate
                    // the process-wide token across concurrent threads; fall back to locked process token only if needed.
                    if (ImpersonateSelf(2)) // SecurityImpersonation
                    {
                        impersonated = true;
                        if (OpenThreadToken(GetCurrentThread(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, true, out threadToken) && threadToken != IntPtr.Zero)
                        {
                            TOKEN_PRIVILEGES tmp1, tmp2;
                            TryEnablePrivilegeOnToken(threadToken, "SeBackupPrivilege", out tmp1);
                            TryEnablePrivilegeOnToken(threadToken, "SeRestorePrivilege", out tmp2);
                        }
                    }
                    else
                    {
                        System.Threading.Monitor.Enter(_privSync, ref lockTaken);
                        if (OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out procToken) && procToken != IntPtr.Zero)
                        {
                            backupEnabled = TryEnablePrivilegeOnToken(procToken, "SeBackupPrivilege", out prevBackup);
                            restoreEnabled = TryEnablePrivilegeOnToken(procToken, "SeRestorePrivilege", out prevRestore);
                        }
                    }
                    h = CreateFileW(
                        ToExtendedPath(full),
                        READ_CONTROL | WRITE_DAC | FILE_READ_ATTRIBUTES,
                        FILE_SHARE_ALL,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,
                        IntPtr.Zero);
                    openErr = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                }
                if (h.IsInvalid)
                {
                    h.Dispose();
                    throw new Win32Exception(openErr);
                }
                using (h)
                {
                    BY_HANDLE_FILE_INFORMATION fi;
                    if (!GetFileInformationByHandle(h, out fi))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if ((fi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                        throw new UnauthorizedAccessException("Refused reparse-point DLL path: " + path);
                    if ((fi.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                        throw new UnauthorizedAccessException("Refused directory target for DLL ACL: " + path);
                    if (requireSingleLink && fi.nNumberOfLinks > 1u)
                        throw new UnauthorizedAccessException("Refused multi-link DLL path: " + path);

                    string finalPath = GetFinalPathClean(h);
                    if (string.IsNullOrEmpty(finalPath) || !IsLocalDrivePath(finalPath))
                        throw new UnauthorizedAccessException("Refused unverifiable final DLL path: " + path);

                    if (!requireSingleLink && fi.nNumberOfLinks > 1u)
                    {
                        // Legitimate admin-owned hardlink (e.g. DriverStore <-> System32): GetFinalPathNameByHandleW
                        // returns one of the sibling link names; verify same DLL filename and admin-owned canonical folder.
                        if (!string.Equals(Path.GetFileName(finalPath), Path.GetFileName(expectedFull), StringComparison.OrdinalIgnoreCase))
                            throw new UnauthorizedAccessException("Refused renamed hardlinked DLL target: " + path);
                        string finalDir = Path.GetDirectoryName(finalPath);
                        if (string.IsNullOrEmpty(finalDir) || !TestPathAdminOwnedOnly(finalDir))
                            throw new UnauthorizedAccessException("Refused hardlinked DLL resolving outside admin-owned directory: " + path);
                    }
                    else if (requireExactFinalPath)
                    {
                        if (!string.Equals(finalPath, expectedFull, StringComparison.OrdinalIgnoreCase))
                            throw new UnauthorizedAccessException("Refused redirected DLL path: " + path);
                    }
                    else
                    {
                        if (!string.Equals(Path.GetFileName(finalPath), Path.GetFileName(expectedFull), StringComparison.OrdinalIgnoreCase))
                            throw new UnauthorizedAccessException("Refused renamed final DLL target: " + path);
                        if (IsProtectedRootRedirect(finalPath, expectedFull))
                            throw new UnauthorizedAccessException("Refused DLL target redirecting into protected system directory: " + path);
                    }

                    HandleFileSecurity sec = new HandleFileSecurity(h);
                    return sec.ApplyOrRestoreDeny(h, applyDeny, interactiveOnly);
                }
            }
            finally
            {
                if (threadToken != IntPtr.Zero) CloseHandle(threadToken);
                if (impersonated) try { RevertToSelf(); } catch { }
                if (procToken != IntPtr.Zero)
                {
                    try
                    {
                        if (restoreEnabled && prevRestore.PrivilegeCount > 0u)
                            AdjustTokenPrivileges(procToken, false, ref prevRestore, 0u, IntPtr.Zero, IntPtr.Zero);
                        if (backupEnabled && prevBackup.PrivilegeCount > 0u)
                            AdjustTokenPrivileges(procToken, false, ref prevBackup, 0u, IntPtr.Zero, IntPtr.Zero);
                    }
                    catch { }
                    finally { CloseHandle(procToken); }
                }
                if (lockTaken) System.Threading.Monitor.Exit(_privSync);
            }
        }

        // Expands 8.3 short filenames (e.g. C:\PROGRA~1\...) even if trailing path segments do not yet exist.
        public static string ExpandShortPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            string full;
            try { full = Path.GetFullPath(path); } catch { return path; }
            if (!IsLocalDrivePath(full)) return full;
            string cur = full.TrimEnd('\\');
            if (cur.Length == 2 && cur[1] == ':') cur += "\\";
            List<string> tail = new List<string>();
            while (cur.Length > 3 && !File.Exists(cur) && !Directory.Exists(cur))
            {
                string leaf = Path.GetFileName(cur);
                string par = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(par) || string.Equals(par, cur, StringComparison.OrdinalIgnoreCase)) break;
                tail.Add(leaf);
                cur = par;
            }
            if (File.Exists(cur) || Directory.Exists(cur))
            {
                StringBuilder sb = new StringBuilder(1024);
                uint len = GetLongPathNameW(cur, sb, (uint)sb.Capacity);
                if (len >= (uint)sb.Capacity && len <= 32768u)
                {
                    sb.EnsureCapacity((int)len + 2);
                    len = GetLongPathNameW(cur, sb, (uint)sb.Capacity);
                }
                if (len > 0 && len < (uint)sb.Capacity) cur = sb.ToString();
            }
            for (int i = tail.Count - 1; i >= 0; i--)
                cur = Path.Combine(cur, tail[i]);
            return cur;
        }

        static bool HasAnyAncestorReparsePoint(string fullPath)
        {
            try
            {
                string cur = fullPath.TrimEnd('\\');
                while (cur.Length > 3)
                {
                    uint attrs = GetFileAttributesW(ToExtendedPath(cur));
                    if (attrs == INVALID_FILE_ATTRIBUTES)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != 2 && err != 3) return true; // fail closed on ERROR_ACCESS_DENIED etc.
                    }
                    else if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        return true;
                    }
                    string par = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(par) || string.Equals(par, cur, StringComparison.OrdinalIgnoreCase)) break;
                    cur = par;
                }
            }
            catch { return true; }
            return false;
        }

        static bool ClearReadOnlyOnHandle(SafeFileHandle h, uint curAttrs)
        {
            if ((curAttrs & FILE_ATTRIBUTE_READONLY) == 0) return true;
            FILE_BASIC_INFO bi = new FILE_BASIC_INFO();
            uint nextAttrs = curAttrs & ~FILE_ATTRIBUTE_READONLY;
            if (nextAttrs == 0) nextAttrs = 0x00000080u; // FILE_ATTRIBUTE_NORMAL
            bi.FileAttributes = nextAttrs;
            return SetFileInformationByHandle(h, 0, ref bi, (uint)Marshal.SizeOf(typeof(FILE_BASIC_INFO)));
        }

        static bool MarkDeleteOnHandle(SafeFileHandle h)
        {
            FILE_DISPOSITION_INFO di = new FILE_DISPOSITION_INFO();
            di.DeleteFile = 1;
            return SetFileInformationByHandle(h, 4, ref di, (uint)Marshal.SizeOf(typeof(FILE_DISPOSITION_INFO)));
        }

        // Handle-based recursive cache cleaner: verifies every directory and file on an open FILE_FLAG_OPEN_REPARSE_POINT
        // handle (GetFileInformationByHandle + GetFinalPathNameByHandleW) and clears ReadOnly / deletes via
        // SetFileInformationByHandle on that same verified handle (immune to junction-swap TOCTOU).
        public static CacheCleanResult CleanCacheDirectorySafe(string rootPath)
        {
            CacheCleanResult res = new CacheCleanResult();
            if (string.IsNullOrWhiteSpace(rootPath)) { res.AbortedRootUnsafe = true; return res; }
            string rootFull;
            try { rootFull = ExpandShortPath(rootPath).TrimEnd('\\'); }
            catch { res.AbortedRootUnsafe = true; return res; }
            if (!IsLocalDrivePath(rootFull + "\\") || rootFull.Length <= 3) { res.AbortedRootUnsafe = true; return res; }
            if (!Directory.Exists(rootFull)) return res;
            if (HasAnyAncestorReparsePoint(rootFull)) { res.AbortedRootUnsafe = true; return res; }
            StringBuilder pathSb = new StringBuilder(1024);

            using (SafeFileHandle rootH = CreateFileW(
                ToExtendedPath(rootFull),
                FILE_READ_ATTRIBUTES,
                FILE_SHARE_ALL,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero))
            {
                if (rootH.IsInvalid) { res.AbortedRootUnsafe = true; return res; }
                BY_HANDLE_FILE_INFORMATION rfi;
                if (!GetFileInformationByHandle(rootH, out rfi) ||
                    (rfi.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 ||
                    (rfi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    res.AbortedRootUnsafe = true;
                    return res;
                }
                string rootFinal = GetFinalPathClean(rootH, pathSb).TrimEnd('\\');
                if (!string.Equals(rootFinal, rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    res.AbortedRootUnsafe = true;
                    return res;
                }
            }

            string rootPrefix = rootFull + "\\";
            Stack<KeyValuePair<string, int>> stack = new Stack<KeyValuePair<string, int>>();
            List<string> subDirs = new List<string>();
            stack.Push(new KeyValuePair<string, int>(rootFull, 0));
            int visited = 0;

            while (stack.Count > 0 && visited < 250000)
            {
                KeyValuePair<string, int> item = stack.Pop();
                string curDir = item.Key;
                int depth = item.Value;
                if (depth > 32) { res.SkippedUnsafe++; continue; }

                // Verify the directory itself on a no-follow handle before enumerating it.
                using (SafeFileHandle dirH = CreateFileW(
                    ToExtendedPath(curDir),
                    FILE_READ_ATTRIBUTES,
                    FILE_SHARE_ALL,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                    IntPtr.Zero))
                {
                    if (dirH.IsInvalid) continue;
                    BY_HANDLE_FILE_INFORMATION dfi;
                    if (!GetFileInformationByHandle(dirH, out dfi) ||
                        (dfi.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 ||
                        (dfi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                    {
                        res.SkippedUnsafe++;
                        continue;
                    }
                    string dirFinal = GetFinalPathClean(dirH, pathSb).TrimEnd('\\');
                    if (!string.Equals(dirFinal, curDir, StringComparison.OrdinalIgnoreCase) ||
                        (!string.Equals(dirFinal, rootFull, StringComparison.OrdinalIgnoreCase) &&
                         !dirFinal.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        res.SkippedUnsafe++;
                        continue;
                    }
                }

                WIN32_FIND_DATAW fd;
                IntPtr hFind = FindFirstFileExW(ToExtendedPath(curDir) + @"\*", 1, out fd, 0, IntPtr.Zero, 2u);
                if (hFind == INVALID_HANDLE_VALUE) continue;
                try
                {
                    do
                    {
                        string name = fd.cFileName;
                        if (string.IsNullOrEmpty(name) || name == "." || name == "..") continue;
                        visited++;
                        if (visited > 250000) break;

                        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                        {
                            res.SkippedUnsafe++;
                            if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) res.SkippedFiles++;
                            continue;
                        }

                        string childPath = curDir + "\\" + name;
                        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
                        {
                            stack.Push(new KeyValuePair<string, int>(childPath, depth + 1));
                            subDirs.Add(childPath);
                        }
                        else
                        {
                            bool wantRoClear = (fd.dwFileAttributes & FILE_ATTRIBUTE_READONLY) != 0;
                            string extChild = ToExtendedPath(childPath);
                            SafeFileHandle fh = CreateFileW(
                                extChild,
                                DELETE | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES,
                                FILE_SHARE_ALL,
                                IntPtr.Zero,
                                OPEN_EXISTING,
                                FILE_FLAG_OPEN_REPARSE_POINT,
                                IntPtr.Zero);
                            if (fh.IsInvalid && !wantRoClear && Marshal.GetLastWin32Error() == 5)
                            {
                                fh.Dispose();
                                fh = CreateFileW(
                                    extChild,
                                    DELETE | FILE_READ_ATTRIBUTES,
                                    FILE_SHARE_ALL,
                                    IntPtr.Zero,
                                    OPEN_EXISTING,
                                    FILE_FLAG_OPEN_REPARSE_POINT,
                                    IntPtr.Zero);
                            }
                            using (fh)
                            {
                                if (fh.IsInvalid)
                                {
                                    res.SkippedFiles++;
                                    continue;
                                }
                                BY_HANDLE_FILE_INFORMATION ffi;
                                if (!GetFileInformationByHandle(fh, out ffi) ||
                                    (ffi.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0)
                                {
                                    res.SkippedUnsafe++;
                                    res.SkippedFiles++;
                                    continue;
                                }
                                string fFinal = GetFinalPathClean(fh, pathSb);
                                if (!string.Equals(fFinal, childPath, StringComparison.OrdinalIgnoreCase) ||
                                    !fFinal.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                                {
                                    res.SkippedUnsafe++;
                                    res.SkippedFiles++;
                                    continue;
                                }
                                if ((ffi.dwFileAttributes & FILE_ATTRIBUTE_READONLY) != 0)
                                {
                                    ClearReadOnlyOnHandle(fh, ffi.dwFileAttributes);
                                }
                                if (MarkDeleteOnHandle(fh))
                                {
                                    long fsize = ((long)ffi.nFileSizeHigh << 32) | ffi.nFileSizeLow;
                                    res.DeletedFiles++;
                                    res.FreedBytes += fsize;
                                }
                                else
                                {
                                    res.SkippedFiles++;
                                }
                            }
                        }
                    } while (FindNextFileW(hFind, out fd));
                }
                finally
                {
                    FindClose(hFind);
                }
            }

            // Bottom-up empty subdirectory removal via verified open handle (never deletes rootFull).
            for (int si = subDirs.Count - 1; si >= 0; si--)
            {
                string sub = subDirs[si];
                if (!sub.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using (SafeFileHandle sh = CreateFileW(
                        ToExtendedPath(sub),
                        DELETE | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES,
                        FILE_SHARE_ALL,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                        IntPtr.Zero))
                    {
                        if (sh.IsInvalid) continue;
                        BY_HANDLE_FILE_INFORMATION sfi;
                        if (!GetFileInformationByHandle(sh, out sfi) ||
                            (sfi.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 ||
                            (sfi.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                            continue;
                        string sFinal = GetFinalPathClean(sh, pathSb).TrimEnd('\\');
                        if (!string.Equals(sFinal, sub, StringComparison.OrdinalIgnoreCase) ||
                            !sFinal.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if ((sfi.dwFileAttributes & FILE_ATTRIBUTE_READONLY) != 0)
                            ClearReadOnlyOnHandle(sh, sfi.dwFileAttributes);
                        MarkDeleteOnHandle(sh);
                    }
                }
                catch { }
            }

            return res;
        }
    }
}
