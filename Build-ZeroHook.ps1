# Builds ZeroHook.exe from ZeroHook.ps1 and launcher\ZeroHookLauncher.cs: windowed (no console), asks for admin
# rights, native 64-bit (x64), STA for WPF, standard .NET resources, and version info read from $AppVersion in
# ZeroHook.ps1. Uses modern Roslyn (.NET SDK csc.dll / Visual Studio csc.exe) when installed so the exe gets modern
# PE headers (Subsystem 6.0, High-Entropy ASLR, deterministic build), falling back to Windows' built-in .NET 4.x
# csc.exe if no .NET SDK is present (unless -RequireRoslyn is passed).
#
# Run from this folder:  powershell -NoProfile -ExecutionPolicy Bypass -File .\Build-ZeroHook.ps1
# Or double-click Build-ZeroHook.cmd.
param(
    [string]$OutputFile = (Join-Path $PSScriptRoot "ZeroHook.exe"),
    [switch]$RequireRoslyn
)

$ErrorActionPreference = "Stop"

$scriptFile   = Join-Path $PSScriptRoot "ZeroHook.ps1"
$launcherCs   = Join-Path $PSScriptRoot "launcher\ZeroHookLauncher.cs"
$nativeCs     = Join-Path $PSScriptRoot "launcher\ZeroHookNative.cs"
$manifestFile = Join-Path $PSScriptRoot "launcher\ZeroHook.manifest"
$iconFile     = Join-Path $PSScriptRoot "assets\ZeroHook.ico"

$fxDir    = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319"
$legacyCsc = Join-Path $fxDir "csc.exe"
$wpfDir   = Join-Path $fxDir "WPF"
$smaDll   = $null
if ($PSVersionTable.PSEdition -ne "Core") {
    $smaDll = [System.Management.Automation.PowerShell].Assembly.Location
} else {
    $gacSma = Join-Path $env:WINDIR "Microsoft.Net\assembly\GAC_MSIL\System.Management.Automation\v4.0_3.0.0.0__31bf3856ad364e35\System.Management.Automation.dll"
    if (Test-Path -LiteralPath $gacSma -PathType Leaf) {
        $smaDll = $gacSma
    } else {
        $gacHit = Get-ChildItem -Path (Join-Path $env:WINDIR "Microsoft.Net\assembly\GAC_MSIL\System.Management.Automation\v4.0_*") -Filter "System.Management.Automation.dll" -Recurse -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($gacHit) { $smaDll = $gacHit.FullName }
    }
}
$refs = @(
    (Join-Path $fxDir "mscorlib.dll"),
    (Join-Path $fxDir "System.dll"),
    (Join-Path $fxDir "System.Core.dll"),
    (Join-Path $fxDir "System.Xaml.dll"),
    (Join-Path $wpfDir "PresentationFramework.dll"),
    (Join-Path $wpfDir "PresentationCore.dll"),
    (Join-Path $wpfDir "WindowsBase.dll"),
    $smaDll
)

foreach ($f in (@($scriptFile, $launcherCs, $nativeCs, $manifestFile, $iconFile) + $refs)) {
    if (-not $f -or -not (Test-Path -LiteralPath $f -PathType Leaf)) {
        throw "Missing required file: $f"
    }
}

# Locate modern Roslyn compiler (.NET SDK csc.dll via dotnet, or Visual Studio MSBuild Roslyn csc.exe)
$compilerMode = $null
$compilerExe  = $null
$roslynDll    = $null
$compilerTag  = ""

$dotnetRoots = @()
foreach ($candRoot in @(
    $env:DOTNET_ROOT,
    $(if ($env:ProgramW6432) { Join-Path $env:ProgramW6432 "dotnet" }),
    $(if ($env:ProgramFiles) { Join-Path $env:ProgramFiles "dotnet" })
)) {
    if ($candRoot -and (Test-Path -LiteralPath (Join-Path $candRoot "dotnet.exe") -PathType Leaf)) {
        $dotnetRoots += $candRoot
    }
}
$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnetCmd -and $dotnetCmd.Source -and (Test-Path -LiteralPath $dotnetCmd.Source -PathType Leaf)) {
    $dotnetRoots += Split-Path -Parent $dotnetCmd.Source
}
$dotnetRoots = @($dotnetRoots | Where-Object { $_ } | ForEach-Object { $_.TrimEnd('\') } | Select-Object -Unique)
if ($dotnetRoots.Count -gt 0) {
    $sdkDlls = @()
    foreach ($root in $dotnetRoots) {
        $rootDotnet = Join-Path $root "dotnet.exe"
        if (-not (Test-Path -LiteralPath $rootDotnet -PathType Leaf)) { continue }
        $sdkDir = Join-Path $root "sdk"
        if (Test-Path -LiteralPath $sdkDir -PathType Container) {
            $sdkDlls += Get-ChildItem -LiteralPath $sdkDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                $cand = Join-Path $_.FullName "Roslyn\bincore\csc.dll"
                if (Test-Path -LiteralPath $cand -PathType Leaf) {
                    $ver = [version]"0.0.0"
                    if ($_.Name -match '^(\d+\.\d+\.\d+)') { $ver = [version]$Matches[1] }
                    [PSCustomObject]@{ Path = $cand; DotnetExe = $rootDotnet; Ver = $ver; IsStable = ($_.Name -notmatch '-'); Label = $_.Name }
                }
            }
        }
    }
    $best = $sdkDlls | Sort-Object Ver, IsStable, Label -Descending | Select-Object -First 1
    if ($best) {
        $compilerMode = "roslyn-dotnet"
        $compilerExe  = $best.DotnetExe
        $roslynDll    = $best.Path
        $compilerTag  = "Roslyn (.NET SDK $($best.Label))"
    }
}

if (-not $compilerMode) {
    $vsRoots = @(
        $(if ($env:ProgramFiles) { Join-Path $env:ProgramFiles "Microsoft Visual Studio" }),
        $(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio" })
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Container) }
    foreach ($vsRoot in $vsRoots) {
        $vsCsc = Get-ChildItem -Path "$vsRoot\*\*\MSBuild\Current\Bin\Roslyn\csc.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1
        if ($vsCsc) {
            $compilerMode = "roslyn-exe"
            $compilerExe  = $vsCsc.FullName
            $compilerTag  = "Roslyn (Visual Studio)"
            break
        }
    }
}

if (-not $compilerMode) {
    if ($RequireRoslyn) {
        throw "Modern Roslyn compiler (.NET SDK or Visual Studio) was not found. Install the .NET SDK or run without -RequireRoslyn to fall back to Windows' built-in csc.exe."
    }
    if (-not (Test-Path -LiteralPath $legacyCsc -PathType Leaf)) {
        throw "No C# compiler found (neither .NET SDK Roslyn nor $legacyCsc)."
    }
    Write-Warning "Roslyn (.NET SDK) not found; falling back to Windows' built-in .NET 4.x csc.exe."
    $compilerMode = "legacy-csc"
    $compilerExe  = $legacyCsc
    $compilerTag  = "Windows .NET 4.x csc.exe"
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$content = [System.IO.File]::ReadAllText($scriptFile, $utf8NoBom)
if ($content -notmatch '(?m)^\s*\$AppVersion\s*=\s*"(\d+\.\d+\.\d+)"') {
    throw "Could not find `$AppVersion in ZeroHook.ps1"
}
$version = $Matches[1]
# Optional pre-release tag ("beta1"); shown in the description and build output, not in the numeric FileVersion
$preRelease = if ($content -match '(?m)^\s*\$AppPreRelease\s*=\s*"([^"]*)"') { $Matches[1] } else { "" }
if ($preRelease -and $preRelease -notmatch '^[A-Za-z0-9._-]+$') {
    throw "Invalid `$AppPreRelease value in ZeroHook.ps1: '$preRelease'"
}
$displayVersion = if ($preRelease) { "$version $preRelease" } else { $version }
$asmVer = "$version.0"

if (-not [System.IO.Path]::IsPathRooted($OutputFile)) {
    $OutputFile = [System.IO.Path]::GetFullPath((Join-Path $PWD.ProviderPath $OutputFile))
} else {
    $OutputFile = [System.IO.Path]::GetFullPath($OutputFile)
}

# ZeroHook runs as administrator, so from a normal window its path can't be read; check that the
# exe can actually be replaced instead (a running copy, or an antivirus scan, keeps it locked)
if (Test-Path -LiteralPath $OutputFile) {
    $fs = $null
    try {
        $fs = [System.IO.File]::Open($OutputFile, 'Open', 'ReadWrite', 'None')
    } catch {
        throw "$OutputFile is in use. Close ZeroHook (and any window started from it) and run the build again."
    } finally {
        if ($fs) { try { $fs.Dispose() } catch { } }
    }
    Copy-Item -LiteralPath $OutputFile -Destination "$OutputFile.bak" -Force
    Write-Host "Previous build kept as $(Split-Path -Leaf $OutputFile).bak"
} else {
    $outDir = Split-Path -Parent $OutputFile
    if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }
}

$tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("ZeroHook-Build-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null

try {
    $asmInfoPath = Join-Path $tempDir "AssemblyInfo.generated.cs"
    $asmInfo = @"
using System.Reflection;
using System.Resources;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[assembly: AssemblyTitle("ZeroHook")]
[assembly: AssemblyDescription("ZeroHook v$displayVersion - Made by: GS | Bloat & Overlay Blocker + Real-Time Game DLL Hook Detector")]
[assembly: AssemblyConfiguration("Release")]
[assembly: AssemblyCompany("GS")]
[assembly: AssemblyProduct("ZeroHook")]
[assembly: AssemblyCopyright("Copyright (C) 2026 GS-ZeroHook and contributors")]
[assembly: AssemblyVersion("$asmVer")]
[assembly: AssemblyFileVersion("$asmVer")]
[assembly: AssemblyInformationalVersion("$displayVersion")]
[assembly: NeutralResourcesLanguage("en-US")]
[assembly: ComVisible(false)]
[assembly: Guid("9e6b4f3d-4a2b-4d7c-9c8a-2f1e0d5a7b3c")]
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: CompilationRelaxations(8)]
[assembly: RuntimeCompatibility(WrapNonExceptionThrows = true)]
"@
    [System.IO.File]::WriteAllText($asmInfoPath, $asmInfo, $utf8NoBom)

    # Embed ZeroHook.ps1 and ZeroHook.ico inside a standard .NET .resources table (read via ResourceManager)
    if (-not ("System.Resources.ResourceWriter" -as [type])) {
        Add-Type -AssemblyName System.Resources.Writer -ErrorAction Stop
    }
    $resPath = Join-Path $tempDir "ZeroHook.Properties.Resources.resources"
    $rw = New-Object System.Resources.ResourceWriter($resPath)
    try {
        $rw.AddResource("MainScript", $content)
        $rw.AddResource("AppIcon", [System.IO.File]::ReadAllBytes($iconFile))
        $rw.Generate()
    } finally {
        $rw.Close()
    }

    $stagedOut = Join-Path $tempDir (Split-Path -Leaf $OutputFile)
    $rspArgs = @()
    $rspArgs += @(
        "/nologo",
        "/nostdlib+",
        "/noconfig",
        "/target:winexe",
        "/platform:x64",
        "/optimize+",
        "/filealign:512",
        "/debug-",
        "/highentropyva+",
        "/subsystemversion:6.00",
        "/out:$stagedOut",
        "/win32icon:$iconFile",
        "/win32manifest:$manifestFile",
        "/resource:$resPath,ZeroHook.Properties.Resources.resources"
    )
    if ($compilerMode -ne "legacy-csc") {
        $rspArgs += @("/langversion:7.3", "/deterministic+")
    }
    foreach ($r in $refs) { $rspArgs += "/reference:$r" }
    $rspArgs += @($launcherCs, $nativeCs, $asmInfoPath)

    $rspPath = Join-Path $tempDir "csc.rsp"
    $rspLines = @($rspArgs | ForEach-Object {
        if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
    })
    $utf8Bom = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllLines($rspPath, $rspLines, $utf8Bom)

    $cmdLine = if ($compilerMode -eq "roslyn-dotnet") {
        "`"$roslynDll`" `"@$rspPath`""
    } else {
        "`"@$rspPath`""
    }

    Write-Host "Building ZeroHook $displayVersion with $compilerTag ..."
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $compilerExe
    $psi.Arguments = $cmdLine
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    $exitCode = 0
    $stdOut = ""
    $stdErr = ""
    try {
        $stdErrTask = $proc.StandardError.ReadToEndAsync()
        $stdOut = $proc.StandardOutput.ReadToEnd()
        $proc.WaitForExit()
        $stdErr = $stdErrTask.GetAwaiter().GetResult()
        $exitCode = $proc.ExitCode
    } finally {
        $proc.Dispose()
    }

    if ($exitCode -ne 0) {
        throw "Compiler ($compilerTag) failed (exit $exitCode):`n$stdOut`n$stdErr"
    }
    if (-not (Test-Path -LiteralPath $stagedOut -PathType Leaf)) {
        throw "Compiler ($compilerTag) reported success but produced no output file."
    }
    if (Test-Path -LiteralPath $OutputFile) {
        [System.IO.File]::Copy($stagedOut, $OutputFile, $true)
    } else {
        [System.IO.File]::Move($stagedOut, $OutputFile)
    }
} finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}

$info = (Get-Item -LiteralPath $OutputFile).VersionInfo
$sizeKb = [math]::Round((Get-Item -LiteralPath $OutputFile).Length / 1KB)
Write-Host "Built $OutputFile ($sizeKb KB) | ZeroHook v$displayVersion | FileVersion $($info.FileVersion) | $compilerTag"
