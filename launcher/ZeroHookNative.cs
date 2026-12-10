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
                    GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero)) {
                    if (h.IsInvalid) return path;
                    StringBuilder sb = new StringBuilder(1024);
                    uint len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                    if (len == 0) return path;
                    if (len >= sb.Capacity) {
                        sb.EnsureCapacity((int)len + 2);
                        len = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                        if (len == 0) return path;
                    }
                    string resolved = sb.ToString();
                    if (resolved.StartsWith(@"\\?\")) {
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
            if (String.IsNullOrWhiteSpace(subKey) || !subKey.StartsWith("SOFTWARE\\Policies\\", StringComparison.OrdinalIgnoreCase) || subKey.Contains(".."))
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
                                key.SetValue(name, value, RegistryValueKind.DWord);
                            }
                        }
                    }
                    Guid regExt = new Guid("35378EAC-683F-11D2-A89A-00C04FBBCFA2");
                    Guid editor = new Guid("EA502722-A23D-11D1-A7D3-0000F87571E3");
                    policy.Save(true, !deleteValue, ref regExt, ref editor);
                } catch (Exception ex) { failure = ex; }
                finally {
                    try { if (policy != null) Marshal.FinalReleaseComObject(policy); } catch { }
                }
            });
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            worker.Join();
            if (failure != null) throw failure;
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

    public static class PowerModeNative {
        public delegate void ModeCallback(int mode, IntPtr context);
        [DllImport("powrprof.dll")] private static extern int PowerRegisterForEffectivePowerModeNotifications(uint version, ModeCallback callback, IntPtr context, out IntPtr handle);
        [DllImport("powrprof.dll")] private static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr handle);
        // Kept in a static field so the callback isn't collected while Windows still calls it
        private static readonly ModeCallback Keep = OnModeChanged;
        private static volatile int mode = -1;
        private static IntPtr handle = IntPtr.Zero;
        private static void OnModeChanged(int newMode, IntPtr context) { mode = newMode; }
        // -1 until Windows has reported once
        public static int Mode { get { return mode; } }
        public static int Start() {
            if (handle != IntPtr.Zero) return 0;
            // 2 = EFFECTIVE_POWER_MODE_V2, the version that also reports Game Mode
            return PowerRegisterForEffectivePowerModeNotifications(2, Keep, IntPtr.Zero, out handle);
        }
        public static void Stop() {
            if (handle != IntPtr.Zero) {
                PowerUnregisterFromEffectivePowerModeNotifications(handle);
                handle = IntPtr.Zero;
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
        const int ERROR_BAD_LENGTH = 24;
        static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        static Dictionary<string, string> driveMap;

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
        [DllImport("ntdll.dll")]
        static extern int NtQueryTimerResolution(out uint min, out uint max, out uint cur);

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
                uint tMin, tMax, tCur;
                if (NtQueryTimerResolution(out tMin, out tMax, out tCur) == 0 && tCur > 0) {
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

        public static List<ModuleEntry> GetModules(int pid) {
            IntPtr snap = INVALID_HANDLE_VALUE;
            int err = 0;
            // ERROR_BAD_LENGTH means the module list changed while it was being read; try again
            for (int i = 0; i < 5; i++) {
                snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)pid);
                if (snap != INVALID_HANDLE_VALUE) break;
                err = Marshal.GetLastWin32Error();
                if (err != ERROR_BAD_LENGTH) break;
                System.Threading.Thread.Sleep(25);
            }
            if (snap == INVALID_HANDLE_VALUE) throw new Win32Exception(err);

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
            foreach (string drive in Environment.GetLogicalDrives()) {
                string letter = drive.Substring(0, 2);
                StringBuilder sb = new StringBuilder(1024);
                if (QueryDosDeviceW(letter, sb, (uint)sb.Capacity) > 0) map[sb.ToString()] = letter;
            }
            driveMap = map;
        }

        // Kernel events report \Device\HarddiskVolume3\... paths; turn them into C:\... paths
        public static string DevicePathToDosPath(string devicePath) {
            if (string.IsNullOrEmpty(devicePath)) return devicePath;
            if (devicePath.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) {
                return Environment.GetEnvironmentVariable("SystemRoot") + devicePath.Substring(11);
            }
            if (!devicePath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return devicePath;
            if (driveMap == null) RefreshDriveMap();
            foreach (KeyValuePair<string, string> kv in driveMap) {
                if (devicePath.StartsWith(kv.Key + @"\", StringComparison.OrdinalIgnoreCase)) {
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

        // "NAME=value" strings, or null when the process cannot be opened or read
        public static string[] GetEnvironment(int pid) {
            if (IntPtr.Size != 8) return null;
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
                byte[] block = Read(h, env, (int)size);
                // If the size field was not usable, the read can run past the block: retry smaller
                while (block == null && size > 4096) {
                    size /= 2;
                    block = Read(h, env, (int)size);
                }
                if (block == null) return null;
                List<string> vars = new List<string>();
                foreach (string part in Encoding.Unicode.GetString(block).Split('\0')) {
                    if (part.Length == 0) break; // an empty string ends the block
                    vars.Add(part);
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
                Marshal.ReleaseComObject(store);
            }
        }

        // A shortcut's AppUserModelID: the windows it opens share its taskbar button, and pinning one pins the shortcut
        public static void SetShortcutAppId(string path, string appId) {
            IPropertyStore store = OpenFile(path, GPS_READWRITE);
            try {
                SetString(store, 5, appId);
                Marshal.ThrowExceptionForHR(store.Commit());
            } finally {
                Marshal.ReleaseComObject(store);
            }
        }

        public static string GetShortcutAppId(string path) {
            IPropertyStore store = OpenFile(path, GPS_DEFAULT);
            try {
                return GetString(store, 5);
            } finally {
                Marshal.ReleaseComObject(store);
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
                Marshal.ReleaseComObject(list);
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
                    if (mode.dmPelsWidth == cur.dmPelsWidth && mode.dmPelsHeight == cur.dmPelsHeight && mode.dmDisplayFrequency > maxHz)
                        maxHz = mode.dmDisplayFrequency;
                }
                string monName = dd.DeviceString;
                DISPLAY_DEVICE mon = new DISPLAY_DEVICE();
                mon.cb = Marshal.SizeOf(mon);
                if (EnumDisplayDevices(dd.DeviceName, 0, ref mon, 0) && !string.IsNullOrEmpty(mon.DeviceString))
                    monName = mon.DeviceString;
                DisplayModeInfo info = new DisplayModeInfo();
                info.DeviceName = dd.DeviceName;
                info.MonitorName = monName;
                info.AdapterName = dd.DeviceString;
                info.IsPrimary = (dd.StateFlags & 0x4) != 0;
                info.Width = cur.dmPelsWidth;
                info.Height = cur.dmPelsHeight;
                info.CurrentHz = cur.dmDisplayFrequency;
                info.MaxHzAtRes = maxHz;
                List<int[]> prefEntries;
                if (prefMap.TryGetValue(dd.DeviceName, out prefEntries) && prefEntries.Count > 0)
                {
                    int[] best = null;
                    foreach (int[] e in prefEntries)
                    {
                        if (e[0] == cur.dmPelsWidth && e[1] == cur.dmPelsHeight)
                        {
                            if (best == null || e[2] > best[2]) best = e;
                        }
                    }
                    if (best == null) best = prefEntries[0];
                    info.PreferredWidth = best[0];
                    info.PreferredHeight = best[1];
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
            int sz = Marshal.SizeOf(typeof(D3DKMT_ADAPTERINFO));
            ea.pAdapters = Marshal.AllocHGlobal(sz * (int)ea.NumAdapters);
            try
            {
                if (D3DKMTEnumAdapters2(ref ea) != 0) return list.ToArray();
                int regSz = Marshal.SizeOf(typeof(D3DKMT_ADAPTERREGISTRYINFO));
                IntPtr p4 = Marshal.AllocHGlobal(4);
                IntPtr pReg = Marshal.AllocHGlobal(regSz);
                try
                {
                    for (uint i = 0; i < ea.NumAdapters; i++)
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
                            D3DKMT_CLOSEADAPTER cl = new D3DKMT_CLOSEADAPTER { hAdapter = ai.hAdapter };
                            D3DKMTCloseAdapter(ref cl);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(p4);
                    Marshal.FreeHGlobal(pReg);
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

        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Child(out uint child, uint devInst, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Get_DevNode_Registry_PropertyW(uint devInst, uint property, out uint regDataType, byte[] buffer, ref uint length, uint flags);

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
            uint dt, req;
            byte[] buf = new byte[1024];
            if (SetupDiGetDeviceRegistryPropertyW(h, ref d, prop, out dt, buf, (uint)buf.Length, out req) && req >= 2)
                return System.Text.Encoding.Unicode.GetString(buf, 0, (int)req).TrimEnd('\0');
            return "";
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
            int stride = (IntPtr.Size == 8) ? 20 : 16; // CM_PARTIAL_RESOURCE_DESCRIPTOR (wdm.h pshpack4)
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
                    off += stride;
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
                RegOpenKeyExW(HKEY_LOCAL_MACHINE, @"HARDWARE\RESOURCEMAP\PnP Manager\PnpManager", 0, 0x20019u, out hKey);
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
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

        public static PciIntSupportInfo[] GetPciInterruptSupport()
        {
            List<PciIntSupportInfo> list = new List<PciIntSupportInfo>();
            IntPtr h = SetupDiGetClassDevsW(IntPtr.Zero, "PCI", IntPtr.Zero, 6); // DIGCF_PRESENT | DIGCF_ALLCLASSES
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return list.ToArray();
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(d);
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    uint mask = GetPciDevUint32(h, ref d, 14); // DEVPKEY_PciDevice_InterruptSupport
                    if (mask == 0) continue;
                    System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
                    uint req;
                    if (SetupDiGetDeviceInstanceIdW(h, ref d, sb, (uint)sb.Capacity, out req) && sb.Length > 0)
                    {
                        PciIntSupportInfo item = new PciIntSupportInfo();
                        item.PnpDeviceId = sb.ToString();
                        item.SupportMask = mask;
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
                for (uint i = 0; SetupDiEnumDeviceInfo(h, i, ref d); i++)
                {
                    string desc = GetDevStrProp(h, ref d, 0).Trim(); // SPDRP_DEVICEDESC
                    string svc = GetDevStrProp(h, ref d, 4).Trim();  // SPDRP_SERVICE
                    bool isNvme = (svc.IndexOf("nvme", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                  (desc.IndexOf("NVM Express", StringComparison.OrdinalIgnoreCase) >= 0) ||
                                  (desc.IndexOf("NVMe", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!isNvme) continue;

                    uint curW = GetPciDevUint32(h, ref d, 10);
                    uint maxW = GetPciDevUint32(h, ref d, 12);
                    if (curW == 0 || maxW == 0) continue;

                    System.Text.StringBuilder sb = new System.Text.StringBuilder(512);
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
                                model = System.Text.Encoding.Unicode.GetString(buf, 0, (int)len).TrimEnd('\0').Trim();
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

        // --- Live G-SYNC (NVIDIA nvapi64.dll) / FreeSync (AMD amdadlx64.dll) detection ---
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
                    if (getCaps(priId, cbuf) != 0 || cbuf[16] == 0) return;

                    byte flags = cbuf[17];
                    bool suppVrr = (flags & 0x01) != 0;
                    bool isTrue = (flags & 0x04) != 0;
                    bool curVrr = (flags & 0x10) != 0;

                    int vrrMode = -1;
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
                    if (end > beg + 32u) end = beg + 32u;

                    bool priMatched = false, priSupp = false, priEn = false;
                    bool resMatched = false, resSupp = false, resEn = false;
                    bool anySupp = false, anyEn = false;
                    int validCount = 0;

                    for (uint i = beg; i < end; i++)
                    {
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
            bool foundPri = false;
            for (uint i = 0; i < 32; i++)
            {
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = Marshal.SizeOf(dd);
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if ((dd.StateFlags & 0x1) == 0) continue;
                bool isPri = (dd.StateFlags & 0x4) != 0;
                if (isPri || !foundPri)
                {
                    priDevId = dd.DeviceID ?? "";
                    DEVMODE cur = new DEVMODE();
                    cur.dmSize = (short)Marshal.SizeOf(cur);
                    if (EnumDisplaySettings(dd.DeviceName, -1, ref cur))
                    {
                        priW = cur.dmPelsWidth;
                        priH = cur.dmPelsHeight;
                        priHz = cur.dmDisplayFrequency;
                    }
                    if (isPri) { foundPri = true; break; }
                }
            }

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
        public int GcOver500;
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
        static extern int NtQueryTimerResolution(out uint min, out uint max, out uint cur);

        static volatile bool cancelFlag;
        static volatile bool running;
        static Thread worker;
        public static ZhDpcTimerResult LastResult;

        public static bool IsRunning { get { return running; } }

        public static void Start(int seconds)
        {
            cancelFlag = false;
            LastResult = null;
            running = true;
            worker = new Thread(delegate() { Run(seconds); });
            worker.IsBackground = true;
            worker.Start();
        }

        public static void Cancel() { cancelFlag = true; }
        public static void Join() { if (worker != null) worker.Join(); }

        static double Quantile(double[] sorted, double q)
        {
            int i = (int)Math.Round(q * (sorted.Length - 1));
            if (i < 0) i = 0;
            if (i >= sorted.Length) i = sorted.Length - 1;
            return sorted[i];
        }

        static void Run(int seconds)
        {
            try
            {
                double timerResMs = 0.0;
                try
                {
                    uint tMin, tMax, tCur;
                    if (NtQueryTimerResolution(out tMin, out tMax, out tCur) == 0 && tCur > 0)
                        timerResMs = tCur / 10000.0;
                }
                catch { }
                SetThreadPriority(GetCurrentThread(), 15);
                IntPtr timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0x2, 0x1F0003);
                bool hiRes = timer != IntPtr.Zero;
                if (!hiRes)
                {
                    timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, 0x1F0003);
                    timeBeginPeriod(1);
                }
                long freq = Stopwatch.Frequency;
                int max = seconds * 1000 + 200;
                double[] late = new double[max];
                bool[] gc = new bool[max];
                // 1.25 ms sits mid-way between 0.500 ms / 0.507 ms / 1.000 ms clock ticks so custom
                // 0.500 ms timer resolution cannot cause a bimodal +500 us quantization split.
                long due = -12500L; // 1.25 ms
                long first = Stopwatch.GetTimestamp();
                long stop = first + (long)seconds * freq;
                int n = 0;
                while (n < max && !cancelFlag)
                {
                    long s = Stopwatch.GetTimestamp();
                    if (s >= stop) break;
                    int c0 = GC.CollectionCount(0);
                    SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
                    WaitForSingleObject(timer, 0xFFFFFFFF);
                    long e = Stopwatch.GetTimestamp();
                    late[n] = (e - s) * 1000000.0 / freq - 1250.0;
                    gc[n] = GC.CollectionCount(0) != c0;
                    n++;
                }
                if (!hiRes) timeEndPeriod(1);
                if (timer != IntPtr.Zero) CloseHandle(timer);

                ZhDpcTimerResult res = new ZhDpcTimerResult();
                res.Count = n;
                res.HighResolution = hiRes;
                res.TimerResMs = timerResMs;
                if (n > 0)
                {
                    double[] vals = new double[n];
                    Array.Copy(late, vals, n);
                    double[] sorted = (double[])vals.Clone();
                    Array.Sort(sorted);
                    double med = Quantile(sorted, 0.5);
                    res.MedianUs = med;
                    double[] extra = new double[n];
                    for (int i = 0; i < n; i++)
                    {
                        double ex = vals[i] - med;
                        extra[i] = ex;
                        if (ex > 100.0) res.Over100++;
                        if (ex > 500.0) { res.Over500++; if (gc[i]) res.GcOver500++; }
                        if (ex > 1000.0) res.Over1000++;
                    }
                    Array.Sort(extra);
                    res.P90ExtraUs = Quantile(extra, 0.90);
                    res.P99ExtraUs = Quantile(extra, 0.99);
                    res.P999ExtraUs = Quantile(extra, 0.999);
                    res.WorstExtraUs = extra[n - 1];
                }
                LastResult = res;
            }
            finally
            {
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
        static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returnLength);

        const int CpuSize = 48;
        const int IrqSize = 24;
        const int MaxCpus = 256;

        IntPtr cpuBuf;
        IntPtr irqBuf;
        int cpuLen, irqLen;
        public long Tick;
        public bool Ok;

        public ZhDpcSnap()
        {
            cpuBuf = Marshal.AllocHGlobal(CpuSize * MaxCpus);
            irqBuf = Marshal.AllocHGlobal(IrqSize * MaxCpus);
        }

        public void Take()
        {
            Tick = Stopwatch.GetTimestamp();
            Ok = NtQuerySystemInformation(8, cpuBuf, CpuSize * MaxCpus, out cpuLen) == 0
              && NtQuerySystemInformation(23, irqBuf, IrqSize * MaxCpus, out irqLen) == 0;
        }

        public void Dispose()
        {
            if (cpuBuf != IntPtr.Zero) { Marshal.FreeHGlobal(cpuBuf); cpuBuf = IntPtr.Zero; }
            if (irqBuf != IntPtr.Zero) { Marshal.FreeHGlobal(irqBuf); irqBuf = IntPtr.Zero; }
        }

        public static ZhDpcCpuRow[] Diff(ZhDpcSnap a, ZhDpcSnap b)
        {
            if (a == null || b == null || !a.Ok || !b.Ok) return new ZhDpcCpuRow[0];
            int n = Math.Min(a.cpuLen / CpuSize, b.cpuLen / CpuSize);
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
                r.DpcPct = (Marshal.ReadInt64(b.cpuBuf, p + 24) - Marshal.ReadInt64(a.cpuBuf, p + 24)) / (secs * 1e5);
                r.IrqPct = (Marshal.ReadInt64(b.cpuBuf, p + 32) - Marshal.ReadInt64(a.cpuBuf, p + 32)) / (secs * 1e5);
                r.IrqPerSec = unchecked((uint)Marshal.ReadInt32(b.cpuBuf, p + 40) - (uint)Marshal.ReadInt32(a.cpuBuf, p + 40)) / secs;
                r.DpcPerSec = unchecked((uint)Marshal.ReadInt32(b.irqBuf, q + 4) - (uint)Marshal.ReadInt32(a.irqBuf, q + 4)) / secs;
                r.SwitchesPerSec = unchecked((uint)Marshal.ReadInt32(b.irqBuf, q) - (uint)Marshal.ReadInt32(a.irqBuf, q)) / secs;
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
            public int Over500;
            public int Over1000;
            public Dictionary<int, int> Cpus = new Dictionary<int, int>();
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

        public static ZhEtlParseResult Parse(string etlPath)
        {
            ZhEtlParseResult res = new ZhEtlParseResult();
            res.TopDpc = new ZhDriverDpcRow[0];
            res.TopIsr = new ZhDriverDpcRow[0];
            res.WorstSpikes = new ZhDpcSpikeRow[0];
            try
            {
                if (!File.Exists(etlPath)) { res.Error = "Trace file not found."; return res; }
                byte[] data = File.ReadAllBytes(etlPath);
                List<Ev> events = new List<Ev>(65536);
                Dictionary<ulong, Img> imgMap = new Dictionary<ulong, Img>();
                ulong freq = 0;

                int off = 0;
                int len = data.Length;
                while (off + 0x48 <= len)
                {
                    uint bsize = U32(data, off);
                    if (bsize < 0x48 || off + bsize > (uint)len) break;
                    byte cpu = data[off + 0x28];
                    uint used = U32(data, off + 0x30);
                    int end = off + (int)Math.Min(used, bsize);
                    int p = off + 0x48;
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
                                Ev ev;
                                ev.Kind = 0; // DPC
                                ev.Cpu = cpu;
                                ev.EndTs = ts;
                                ev.StartTs = U64(data, plOff);
                                ev.Routine = U64(data, plOff + 8);
                                events.Add(ev);
                            }
                            else if (group == 0x0F && (etype == 0x43 || etype == 0x32) && plLen >= 16)
                            {
                                Ev ev;
                                ev.Kind = 1; // ISR
                                ev.Cpu = cpu;
                                ev.EndTs = ts;
                                ev.StartTs = U64(data, plOff);
                                ev.Routine = U64(data, plOff + 8);
                                events.Add(ev);
                            }
                            else if (((group == 20 && (etype == 2 || etype == 3 || etype == 4 || etype == 10)) || (group == 3 && etype == 10)) && plLen >= 58)
                            {
                                ulong baseAddr = U64(data, plOff);
                                ulong imgSize = U64(data, plOff + 8);
                                if (baseAddr >= 0xFFFF800000000000UL)
                                {
                                    int strOff = plOff + 56;
                                    int strMax = plLen - 56;
                                    int strBytes = 0;
                                    while (strBytes + 1 < strMax && (data[strOff + strBytes] != 0 || data[strOff + strBytes + 1] != 0))
                                        strBytes += 2;
                                    string full = Encoding.Unicode.GetString(data, strOff, strBytes);
                                    int slash = full.LastIndexOfAny(new char[] { '\\', '/' });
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
                                freq = U64(data, plOff + 256);
                            }
                        }
                        else
                        {
                            esize = U16(data, p);
                        }
                        if (esize < 8) break;
                        p += (esize + 7) & ~7;
                    }
                    off += (int)bsize;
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
                    if (events[i].EndTs < firstTs) firstTs = events[i].EndTs;
                    if (events[i].EndTs > lastTs) lastTs = events[i].EndTs;
                }
                double span = (lastTs > firstTs) ? ((double)(lastTs - firstTs) / (double)freq) : 1.0;
                if (span <= 0) span = 1.0;
                res.SpanSeconds = span;

                Dictionary<string, Acc> dpcStats = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, Acc> isrStats = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);
                List<ZhDpcSpikeRow> spikes = new List<ZhDpcSpikeRow>(256);

                for (int i = 0; i < events.Count; i++)
                {
                    Ev ev = events[i];
                    if (ev.EndTs < ev.StartTs) continue;
                    double us = (double)(ev.EndTs - ev.StartTs) * 1000000.0 / (double)freq;
                    if (us < 0 || us > 1000000.0) continue;
                    double atSec = (ev.StartTs >= firstTs) ? ((double)(ev.StartTs - firstTs) / (double)freq) : 0.0;
                    if (atSec < 0.25) continue; // skip 0.25s trace startup burst

                    string mod = "unknown";
                    int idx = Array.BinarySearch(bases, ev.Routine);
                    if (idx < 0) idx = (~idx) - 1;
                    if (idx >= 0 && idx < imgs.Length && ev.Routine >= imgs[idx].Base && ev.Routine < imgs[idx].Base + imgs[idx].Size)
                        mod = imgs[idx].Name;

                    bool isIsr = (ev.Kind == 1);
                    Dictionary<string, Acc> map = isIsr ? isrStats : dpcStats;
                    Acc a;
                    if (!map.TryGetValue(mod, out a)) { a = new Acc(); map[mod] = a; }
                    a.Count++;
                    a.TotalUs += us;
                    if (us > a.MaxUs) a.MaxUs = us;
                    double lim = isIsr ? 25.0 : 100.0;
                    if (us > lim) a.OverLim++;
                    if (us > 500.0) a.Over500++;
                    if (us > 1000.0) a.Over1000++;
                    int cc; a.Cpus.TryGetValue(ev.Cpu, out cc); a.Cpus[ev.Cpu] = cc + 1;

                    if (us >= lim)
                    {
                        ZhDpcSpikeRow sp = new ZhDpcSpikeRow();
                        sp.Us = us;
                        sp.Kind = isIsr ? "ISR" : "DPC";
                        sp.Driver = mod;
                        sp.Cpu = ev.Cpu;
                        sp.AtSec = atSec;
                        spikes.Add(sp);
                    }
                }

                res.TopDpc = BuildRows("DPC", dpcStats, span, 10);
                res.TopIsr = BuildRows("ISR", isrStats, span, 10);
                spikes.Sort(delegate(ZhDpcSpikeRow x, ZhDpcSpikeRow y) { return y.Us.CompareTo(x.Us); });
                int spCnt = Math.Min(10, spikes.Count);
                res.WorstSpikes = new ZhDpcSpikeRow[spCnt];
                for (int i = 0; i < spCnt; i++) res.WorstSpikes[i] = spikes[i];
                res.Ok = true;
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
            }
            return res;
        }

        static ZhDriverDpcRow[] BuildRows(string kind, Dictionary<string, Acc> map, double span, int limit)
        {
            List<KeyValuePair<string, Acc>> list = new List<KeyValuePair<string, Acc>>(map);
            list.Sort(delegate(KeyValuePair<string, Acc> x, KeyValuePair<string, Acc> y) { return y.Value.TotalUs.CompareTo(x.Value.TotalUs); });
            int n = Math.Min(limit, list.Count);
            ZhDriverDpcRow[] outRows = new ZhDriverDpcRow[n];
            for (int i = 0; i < n; i++)
            {
                string drv = list[i].Key;
                Acc a = list[i].Value;
                List<KeyValuePair<int, int>> cList = new List<KeyValuePair<int, int>>(a.Cpus);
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
                r.Over500 = a.Over500;
                r.Over1000 = a.Over1000;
                r.TopCpus = string.Join(", ", cParts.ToArray());
                outRows[i] = r;
            }
            return outRows;
        }
    }
}
