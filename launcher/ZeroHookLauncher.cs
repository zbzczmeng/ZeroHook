// ZeroHook Launcher - Minimal GPL-3.0 host for ZeroHook.ps1
// Copyright (C) 2026 GS-ZeroHook and contributors
// SPDX-License-Identifier: GPL-3.0-only
//
// ZeroHook is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License, version 3, as published by the Free Software Foundation. It is distributed in the hope that it will be
// useful, but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details: the LICENSE file at
// https://github.com/GS-ZeroHook/ZeroHook, or https://www.gnu.org/licenses/gpl-3.0.html

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ZeroHook
{
    internal static class Program
    {
        private static readonly HashSet<string> ValueParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ForUser",
            "DataDir"
        };

        private static readonly HashSet<string> SwitchParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AutoBlock",
            "DebugLog",
            "RgbTest",
            "ReapplyLaunchers",
            "ShowWelcome",
            "ShowAllApps",
            "AfterUpdate",
            "UserIsAdmin"
        };

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetDllDirectory(string lpPathName);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartSplashSafe()
        {
            LauncherSplash.Start(GetDisplayVersion());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CloseSplashSafe()
        {
            LauncherSplash.Close();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ShowFatalMessageBox(string message)
        {
            System.Windows.MessageBox.Show(
                message,
                "ZeroHook",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
        }

        [STAThread]
        private static int Main(string[] args)
        {
            HardenProcessEnvironment();
            Dictionary<string, object> parsedArgs = ParseArguments(args);
            bool headless = IsHeadlessArgs(parsedArgs);
            if (!headless)
            {
                StartSplashSafe();
            }
            try
            {
                string scriptText = Properties.Resources.MainScript;
                if (string.IsNullOrEmpty(scriptText))
                {
                    if (!headless) CloseSplashSafe();
                    ReportFatal(UseSimplifiedChinese() ? "ZeroHook \u65e0\u6cd5\u52a0\u8f7d\u811a\u672c\u8d44\u6e90\u3002" : "ZeroHook could not load its script resource.", headless);
                    return 1;
                }

                var host = new ZeroHookHost();
                InitialSessionState iss = InitialSessionState.CreateDefault2();
                using (Runspace runspace = RunspaceFactory.CreateRunspace(host, iss))
                {
                    runspace.ApartmentState = ApartmentState.STA;
                    runspace.ThreadOptions = PSThreadOptions.UseCurrentThread;
                    runspace.Open();

                    using (PowerShell ps = PowerShell.Create())
                    {
                        ps.Runspace = runspace;
                        ps.AddScript(scriptText, false);
                        BindArguments(ps, parsedArgs);
                        ps.Invoke();

                        if (ps.HadErrors && !host.ExitRequested && ps.Streams.Error.Count > 0)
                        {
                            var sb = new StringBuilder();
                            foreach (ErrorRecord err in ps.Streams.Error)
                            {
                                sb.AppendLine(err.ToString());
                            }
                            WriteHostErrorLog(sb.ToString());
                        }
                    }
                }

                return host.ExitCode;
            }
            catch (Exception ex)
            {
                if (!headless) CloseSplashSafe();
                WriteHostErrorLog(ex.ToString());
                ReportFatal((UseSimplifiedChinese() ? "ZeroHook \u542f\u52a8\u5931\u8d25\uff1a" : "ZeroHook failed to start: ") + ex.Message, headless);
                return 1;
            }
            finally
            {
                if (!headless) CloseSplashSafe();
            }
        }

        private static string GetDisplayVersion()
        {
            try
            {
                Assembly asm = typeof(Program).Assembly;
                object[] attrs = asm.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                if (attrs != null && attrs.Length > 0)
                {
                    var info = attrs[0] as AssemblyInformationalVersionAttribute;
                    if (info != null && !string.IsNullOrEmpty(info.InformationalVersion))
                    {
                        return info.InformationalVersion;
                    }
                }
                Version v = asm.GetName().Version;
                if (v != null) return v.Major + "." + v.Minor + "." + v.Build;
            }
            catch
            {
            }
            return string.Empty;
        }

        private static Dictionary<string, object> ParseArguments(string[] args)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            if (args == null || args.Length == 0) return result;

            for (int i = 0; i < args.Length; i++)
            {
                string raw = args[i];
                if (string.IsNullOrEmpty(raw)) continue;
                if (raw[0] != '-' && raw[0] != '/') continue;

                string body = raw.Substring(1);
                string name = body;
                string inlineVal = null;
                int colon = body.IndexOf(':');
                if (colon > 0)
                {
                    name = body.Substring(0, colon);
                    inlineVal = body.Substring(colon + 1);
                }

                if (SwitchParams.Contains(name))
                {
                    bool sw = true;
                    if (inlineVal != null)
                    {
                        string v = inlineVal.Trim().TrimStart('$');
                        if (v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0")
                        {
                            sw = false;
                        }
                    }
                    result[name] = sw;
                }
                else if (ValueParams.Contains(name))
                {
                    string val = inlineVal;
                    if (val == null && i + 1 < args.Length)
                    {
                        string next = args[i + 1];
                        bool nextIsKnownParam = false;
                        if (!string.IsNullOrEmpty(next) && (next[0] == '-' || next[0] == '/'))
                        {
                            string nb = next.Substring(1);
                            int nc = nb.IndexOf(':');
                            string nn = nc > 0 ? nb.Substring(0, nc) : nb;
                            nextIsKnownParam = SwitchParams.Contains(nn) || ValueParams.Contains(nn);
                        }
                        if (!nextIsKnownParam)
                        {
                            val = args[++i];
                        }
                    }
                    result[name] = val ?? string.Empty;
                }
            }
            return result;
        }

        private static bool IsSwitchEnabled(Dictionary<string, object> parsedArgs, string name)
        {
            object val;
            return parsedArgs != null && parsedArgs.TryGetValue(name, out val) && val is bool && (bool)val;
        }

        private static bool IsHeadlessArgs(Dictionary<string, object> parsedArgs)
        {
            return IsSwitchEnabled(parsedArgs, "AutoBlock") ||
                   IsSwitchEnabled(parsedArgs, "RgbTest") ||
                   IsSwitchEnabled(parsedArgs, "ReapplyLaunchers");
        }

        private static void BindArguments(PowerShell ps, Dictionary<string, object> parsedArgs)
        {
            if (parsedArgs == null || parsedArgs.Count == 0) return;

            foreach (KeyValuePair<string, object> kv in parsedArgs)
            {
                ps.AddParameter(kv.Key, kv.Value);
            }
        }

        private static void HardenProcessEnvironment()
        {
            // Remove the current working directory from Win32 native DLL search order.
            try { SetDllDirectory(string.Empty); } catch { }

            // Restrict PowerShell 5.1 module auto-loading to trusted system module roots.
            try
            {
                var moduleDirs = new List<string>();
                string sysMods = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules");
                if (Directory.Exists(sysMods)) moduleDirs.Add(sysMods);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrEmpty(pf))
                {
                    string pfMods = Path.Combine(pf, @"WindowsPowerShell\Modules");
                    if (Directory.Exists(pfMods)) moduleDirs.Add(pfMods);
                }
                if (moduleDirs.Count > 0)
                {
                    Environment.SetEnvironmentVariable("PSModulePath", string.Join(";", moduleDirs));
                }
            }
            catch { }
        }

        private static bool IsReparsePoint(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path)) return false;
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }

        private static void WriteHostErrorLog(string text)
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(localAppData) || IsReparsePoint(localAppData)) return;
                string rootDir = Path.Combine(localAppData, "ZeroHook");
                if (IsReparsePoint(rootDir)) return;
                string dir = Path.Combine(rootDir, "Logs");
                if (IsReparsePoint(dir)) return;
                Directory.CreateDirectory(dir);
                if (IsReparsePoint(dir)) return;
                string path = Path.Combine(dir, "zerohook-launcher-error.log");
                if (IsReparsePoint(path)) return;
                using (var sw = new StreamWriter(path, true, Encoding.UTF8))
                {
                    sw.WriteLine("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "]");
                    sw.WriteLine(text);
                }
            }
            catch
            {
            }
        }

        // The launcher runs before PowerShell loads the user's language preference.
        // Use the Windows UI language here; the main window follows its saved setting.
        internal static bool UseSimplifiedChinese()
        {
            string name = CultureInfo.CurrentUICulture.Name;
            return name.Equals("zh", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("zh-SG", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("zh-Hans-", StringComparison.OrdinalIgnoreCase);
        }

        private static void ReportFatal(string message, bool headless)
        {
            if (headless) return;
            try
            {
                ShowFatalMessageBox(message);
            }
            catch
            {
            }
        }
    }

    namespace Properties
    {
        internal static class Resources
        {
            private static readonly ResourceManager _resourceManager = new ResourceManager(
                "ZeroHook.Properties.Resources",
                typeof(Resources).Assembly);

            internal static ResourceManager ResourceManager
            {
                get { return _resourceManager; }
            }

            internal static string MainScript
            {
                get { return ResourceManager.GetString("MainScript", CultureInfo.InvariantCulture); }
            }

            internal static byte[] AppIcon
            {
                get { return ResourceManager.GetObject("AppIcon", CultureInfo.InvariantCulture) as byte[]; }
            }
        }
    }

    public static class LauncherSplash
    {
        private static readonly object _sync = new object();
        private static Dispatcher _dispatcher;
        private static Window _window;
        private static bool _closed;

        public static byte[] GetIconBytes()
        {
            try { return Properties.Resources.AppIcon; }
            catch { return null; }
        }

        internal static void Start(string versionText)
        {
            lock (_sync)
            {
                _closed = false;
            }
            try
            {
                var thread = new Thread(new ParameterizedThreadStart(RunSplash));
                thread.Name = "ZeroHookSplash";
                thread.IsBackground = true;
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start(versionText ?? string.Empty);
            }
            catch
            {
            }
        }

        public static void Close()
        {
            Dispatcher disp;
            Window win;
            lock (_sync)
            {
                _closed = true;
                disp = _dispatcher;
                win = _window;
                _dispatcher = null;
                _window = null;
            }
            if (disp == null) return;
            try
            {
                disp.BeginInvoke(DispatcherPriority.Send, new Action(delegate
                {
                    try { if (win != null) win.Close(); } catch { }
                    try { disp.InvokeShutdown(); } catch { }
                }));
            }
            catch
            {
            }
        }

        private static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static BitmapSource DecodeSplashLogo()
        {
            try
            {
                byte[] iconBytes = Properties.Resources.AppIcon;
                if (iconBytes == null || iconBytes.Length == 0) return null;
                using (var ms = new MemoryStream(iconBytes, false))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(
                        ms,
                        BitmapCreateOptions.None,
                        BitmapCacheOption.OnLoad);
                    if (decoder == null || decoder.Frames == null || decoder.Frames.Count == 0) return null;

                    BitmapFrame best = decoder.Frames[0];
                    for (int i = 1; i < decoder.Frames.Count; i++)
                    {
                        if (decoder.Frames[i].PixelWidth > best.PixelWidth)
                        {
                            best = decoder.Frames[i];
                        }
                    }
                    return best;
                }
            }
            catch
            {
                return null;
            }
        }

        private static void RunSplash(object state)
        {
            try
            {
                lock (_sync) { if (_closed) return; }

                BitmapSource splashLogo = DecodeSplashLogo();

                lock (_sync) { if (_closed) return; }

                string versionText = state as string;
                var bgBrush = FrozenBrush(0x18, 0x18, 0x1B);
                var borderBrush = FrozenBrush(0x3F, 0x3F, 0x46);
                var greenAccent = FrozenBrush(0x16, 0xA3, 0x4A);
                var barTrack = FrozenBrush(0x27, 0x27, 0x2A);
                var barFill = FrozenBrush(0x22, 0xC5, 0x5E);
                var textPrimary = FrozenBrush(0xFF, 0xFF, 0xFF);
                var textMuted = FrozenBrush(0xA1, 0xA1, 0xAA);
                var textVersion = FrozenBrush(0x71, 0x71, 0x7A);
                var uiFont = new FontFamily("Segoe UI");

                var root = new Grid();
                root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2) });
                root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var accentBar = new Border { Background = greenAccent };
                Grid.SetRow(accentBar, 0);
                root.Children.Add(accentBar);

                var body = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(18, 12, 18, 8)
                };
                Grid.SetRow(body, 1);

                if (splashLogo != null)
                {
                    var img = new Image
                    {
                        Source = splashLogo,
                        Width = 38,
                        Height = 38,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 14, 0)
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    body.Children.Add(img);
                }

                var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
                titleRow.Children.Add(new TextBlock
                {
                    Text = "ZeroHook",
                    FontFamily = uiFont,
                    FontSize = 17,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = textPrimary
                });
                if (!string.IsNullOrEmpty(versionText))
                {
                    titleRow.Children.Add(new TextBlock
                    {
                        Text = "v" + versionText,
                        FontFamily = uiFont,
                        FontSize = 11.5,
                        Foreground = textVersion,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(7, 0, 0, 2)
                    });
                }
                textCol.Children.Add(titleRow);
                textCol.Children.Add(new TextBlock
                {
                    Text = Program.UseSimplifiedChinese() ? "\u6b63\u5728\u542f\u52a8..." : "Starting...",
                    FontFamily = uiFont,
                    FontSize = 12,
                    Foreground = textMuted,
                    Margin = new Thickness(0, 2, 0, 0)
                });
                body.Children.Add(textCol);
                root.Children.Add(body);

                var progress = new ProgressBar
                {
                    IsIndeterminate = true,
                    Height = 3,
                    Background = barTrack,
                    Foreground = barFill,
                    BorderThickness = new Thickness(0),
                    Margin = new Thickness(18, 0, 18, 14)
                };
                Grid.SetRow(progress, 2);
                root.Children.Add(progress);

                var outer = new Border
                {
                    Background = bgBrush,
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(1),
                    Child = root
                };

                var win = new Window
                {
                    Title = "ZeroHook",
                    Width = 344,
                    Height = 104,
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    AllowsTransparency = false,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ShowInTaskbar = false,
                    Topmost = true,
                    Background = bgBrush,
                    Content = outer
                };

                Dispatcher disp = Dispatcher.CurrentDispatcher;
                var safetyTimer = new DispatcherTimer(DispatcherPriority.Normal, disp);
                safetyTimer.Interval = TimeSpan.FromSeconds(20);
                safetyTimer.Tick += delegate
                {
                    safetyTimer.Stop();
                    Close();
                };
                win.Closed += delegate
                {
                    safetyTimer.Stop();
                };

                lock (_sync)
                {
                    if (_closed) return;
                    _dispatcher = disp;
                    _window = win;
                }

                safetyTimer.Start();
                win.Show();
                Dispatcher.Run();
            }
            catch
            {
            }
        }
    }

    internal sealed class ZeroHookHost : PSHost
    {
        private readonly Guid _instanceId = Guid.NewGuid();
        private readonly ZeroHookHostUI _ui = new ZeroHookHostUI();
        private readonly Version _version = typeof(ZeroHookHost).Assembly.GetName().Version;

        public int ExitCode { get; private set; }
        public bool ExitRequested { get; private set; }

        public override CultureInfo CurrentCulture { get { return CultureInfo.CurrentCulture; } }
        public override CultureInfo CurrentUICulture { get { return CultureInfo.CurrentUICulture; } }
        public override Guid InstanceId { get { return _instanceId; } }
        public override string Name { get { return "ZeroHook"; } }
        public override PSHostUserInterface UI { get { return _ui; } }
        public override Version Version { get { return _version; } }

        public override void EnterNestedPrompt() { }
        public override void ExitNestedPrompt() { }
        public override void NotifyBeginApplication() { }
        public override void NotifyEndApplication() { }

        public override void SetShouldExit(int exitCode)
        {
            ExitCode = exitCode;
            ExitRequested = true;
        }
    }

    internal sealed class ZeroHookHostUI : PSHostUserInterface
    {
        private readonly ZeroHookRawUI _rawUi = new ZeroHookRawUI();

        public override PSHostRawUserInterface RawUI { get { return _rawUi; } }

        public override Dictionary<string, PSObject> Prompt(string caption, string message, Collection<FieldDescription> descriptions)
        {
            return new Dictionary<string, PSObject>();
        }

        public override int PromptForChoice(string caption, string message, Collection<ChoiceDescription> choices, int defaultChoice)
        {
            return defaultChoice;
        }

        public override PSCredential PromptForCredential(string caption, string message, string userName, string targetName)
        {
            return null;
        }

        public override PSCredential PromptForCredential(string caption, string message, string userName, string targetName, PSCredentialTypes allowedCredentialTypes, PSCredentialUIOptions options)
        {
            return null;
        }

        public override string ReadLine() { return string.Empty; }
        public override SecureString ReadLineAsSecureString() { return new SecureString(); }
        public override void Write(string value) { }
        public override void Write(ConsoleColor foregroundColor, ConsoleColor backgroundColor, string value) { }
        public override void WriteDebugLine(string message) { }
        public override void WriteErrorLine(string value) { }
        public override void WriteLine() { }
        public override void WriteLine(string value) { }
        public override void WriteLine(ConsoleColor foregroundColor, ConsoleColor backgroundColor, string value) { }
        public override void WriteProgress(long sourceId, ProgressRecord record) { }
        public override void WriteVerboseLine(string message) { }
        public override void WriteWarningLine(string message) { }
    }

    internal sealed class ZeroHookRawUI : PSHostRawUserInterface
    {
        private System.Management.Automation.Host.Size _bufferSize = new System.Management.Automation.Host.Size(120, 3000);
        private System.Management.Automation.Host.Size _windowSize = new System.Management.Automation.Host.Size(120, 40);
        private Coordinates _cursorPosition = new Coordinates(0, 0);
        private Coordinates _windowPosition = new Coordinates(0, 0);
        private string _windowTitle = "ZeroHook";

        public override ConsoleColor BackgroundColor { get { return ConsoleColor.Black; } set { } }
        public override System.Management.Automation.Host.Size BufferSize { get { return _bufferSize; } set { _bufferSize = value; } }
        public override Coordinates CursorPosition { get { return _cursorPosition; } set { _cursorPosition = value; } }
        public override int CursorSize { get { return 25; } set { } }
        public override ConsoleColor ForegroundColor { get { return ConsoleColor.Gray; } set { } }
        public override bool KeyAvailable { get { return false; } }
        public override System.Management.Automation.Host.Size MaxPhysicalWindowSize { get { return _windowSize; } }
        public override System.Management.Automation.Host.Size MaxWindowSize { get { return _windowSize; } }
        public override Coordinates WindowPosition { get { return _windowPosition; } set { _windowPosition = value; } }
        public override System.Management.Automation.Host.Size WindowSize { get { return _windowSize; } set { _windowSize = value; } }
        public override string WindowTitle { get { return _windowTitle; } set { _windowTitle = value; } }

        public override void FlushInputBuffer() { }
        public override BufferCell[,] GetBufferContents(Rectangle rectangle) { return new BufferCell[0, 0]; }
        public override KeyInfo ReadKey(ReadKeyOptions options) { return new KeyInfo(); }
        public override void ScrollBufferContents(Rectangle source, Coordinates destination, Rectangle clip, BufferCell fill) { }
        public override void SetBufferContents(Coordinates origin, BufferCell[,] contents) { }
        public override void SetBufferContents(Rectangle rectangle, BufferCell fill) { }
    }
}
