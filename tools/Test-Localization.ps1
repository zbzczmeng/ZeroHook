# SPDX-License-Identifier: GPL-3.0-only
# Localization checks only. Never launch ZeroHook or execute its system optimization code.
[CmdletBinding()]
param(
    [string]$Source,
    [string]$ReportPath,
    [switch]$FailOnMissingStatic
)
$ErrorActionPreference = 'Stop'
if (-not $Source) { $Source = Join-Path (Split-Path $PSScriptRoot -Parent) 'ZeroHook.ps1' }
$sourcePath = (Resolve-Path -LiteralPath $Source).Path
$text = [IO.File]::ReadAllText($sourcePath)
$tokens = $null
$errors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
if ($errors.Count) {
    foreach ($err in $errors) {
        Write-Error ("Line {0}: {1}" -f $err.Extent.StartLineNumber, $err.Message) -ErrorAction Continue
    }
    throw 'PowerShell parser reported errors.'
}

# The catalog is a literal JSON here-string. No application execution is needed to inspect it.
$match = [regex]::Match($text, '(?m)^\s*\$catalogJson = @''\r?\n([\s\S]*?)\r?\n''@')
if (-not $match.Success) { throw 'Embedded catalog not found.' }
$entries = $match.Groups[1].Value | ConvertFrom-Json -ErrorAction Stop
$catalog = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::Ordinal)
foreach ($entry in $entries) {
    $en = [string]$entry.en
    $zh = [string]$entry.zh
    if ([string]::IsNullOrWhiteSpace($en) -or [string]::IsNullOrWhiteSpace($zh)) { throw 'Empty translation entry.' }
    if ($catalog.ContainsKey($en)) { throw "Duplicate translation key: $en" }
    $catalog.Add($en, $zh)
    $enArgs = @([regex]::Matches($en, '\{(\d+)\}') | ForEach-Object { $_.Groups[1].Value } | Sort-Object)
    $zhArgs = @([regex]::Matches($zh, '\{(\d+)\}') | ForEach-Object { $_.Groups[1].Value } | Sort-Object)
    if (($enArgs -join ',') -cne ($zhArgs -join ',')) { throw "Placeholder mismatch: $en" }
    if ($enArgs.Count) {
        $max = [int](($enArgs | ForEach-Object { [int]$_ } | Measure-Object -Maximum).Maximum)
        if ($max -gt 30) { throw "Unexpected format parameter index: $en" }
        $argsForFormat = [object[]]@((0..$max) | ForEach-Object { "arg$_" })
        [void][string]::Format([Globalization.CultureInfo]::InvariantCulture, $en, $argsForFormat)
        [void][string]::Format([Globalization.CultureInfo]::InvariantCulture, $zh, $argsForFormat)
    }
}

# Exact display-attribute coverage is a heuristic. Product names and the language selector are intentional.
$allow = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
foreach ($name in @(
    'ZeroHook', ('Auto / ' + [char]0x81EA + [char]0x52A8), 'English',
    'Steam, Discord, NVIDIA, OBS, Game DVR...', 'MSI, ASUS, Corsair, Razer, Claude, ChatGPT...',
    'AMD Software', 'AMD External Events', 'Bonjour'
)) { [void]$allow.Add($name) }
$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
$missing = New-Object 'System.Collections.Generic.List[string]'
$staticMatches = [regex]::Matches($text, '(?m)(?:^|\s)(Content|Header|Text|Title|ToolTip)="([^"\r\n]+)"')
foreach ($m in $staticMatches) {
    $value = [Net.WebUtility]::HtmlDecode($m.Groups[2].Value)
    if ($value -notmatch '[A-Za-z]' -or $value.StartsWith('{') -or $value.Contains('$')) { continue }
    if (-not $seen.Add($value)) { continue }
    if (-not $catalog.ContainsKey($value) -and -not $allow.Contains($value)) { $missing.Add($value) }
}

# The keep dialog creates these labels and descriptions after loading the XAML.
$keepGroups = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Get-KeepChoiceGroups' }, $true)
foreach ($m in [regex]::Matches($keepGroups.Extent.Text, '(?:Label|Text)\s*=\s*"([^"]+)"')) {
    $key = $m.Groups[1].Value
    if ($key -cne 'Overwolf' -and -not $catalog.ContainsKey($key)) { throw "Missing keep dialog translation: $key" }
}

# Extract and run only the five known UI-localization functions in this test script's scope.
# Do not dot-source ZeroHook.ps1: it needs administrator rights and can change Windows settings.
$functionNames = @('Get-ZeroHookUiPreference', 'Get-ZeroHookUiCulture', 'Get-ZeroHookUiText', 'Convert-ZeroHookUiXml', 'Convert-ZeroHookUiXaml')
foreach ($name in $functionNames) {
    $fn = @($ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq $name }, $true))
    if ($fn.Count -ne 1) { throw "Expected exactly one function named $name." }
    . ([scriptblock]::Create($fn[0].Extent.Text))
}
function Read-ZeroHookSettings { return [PSCustomObject]@{ UiLanguage = $Script:TestLanguage } }
function Reset-TestLocale([string]$Language) {
    $Script:TestLanguage = $Language
    $Script:ZhUiCulture = $null
    $Script:ZhUiCatalog = $null
}
Reset-TestLocale 'zh-CN'
if ((Get-ZeroHookUiCulture) -cne 'zh-CN') { throw 'Chinese selection failed.' }
if ((Get-ZeroHookUiText 'Block Everything') -cne $catalog['Block Everything']) { throw 'Chinese translation failed.' }
if ((Get-ZeroHookUiText 'untranslated-test-key') -cne 'untranslated-test-key') { throw 'English fallback failed.' }
$sample = '<Window xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"><Button x:Name="KeepName" Content="Block Everything" Tag="Block Everything" ToolTip="Choose items that must never be blocked"/></Window>'
[xml]$localized = Convert-ZeroHookUiXaml $sample
$button = $localized.DocumentElement.SelectSingleNode('Button')
if ($button.GetAttribute('Content') -cne $catalog['Block Everything']) { throw 'XAML translation failed.' }
if ($button.GetAttribute('Tag') -cne 'Block Everything' -or $button.GetAttribute('Name','http://schemas.microsoft.com/winfx/2006/xaml') -cne 'KeepName') { throw 'Non-display XAML attribute changed.' }
Reset-TestLocale 'en-US'
if ((Get-ZeroHookUiText 'Block Everything') -cne 'Block Everything') { throw 'English selection failed.' }
if ((Convert-ZeroHookUiXaml $sample) -cne $sample) { throw 'English XAML must be unchanged.' }
Reset-TestLocale 'Auto'
$expectedAuto = if ([Globalization.CultureInfo]::CurrentUICulture.Name -match '^zh-(CN|SG|Hans)(-|$)') { 'zh-CN' } else { 'en-US' }
if ((Get-ZeroHookUiCulture) -cne $expectedAuto) { throw 'Automatic locale selection failed.' }

$report = [ordered]@{
    Source = $sourcePath
    Parser = 'passed'
    LocaleSmoke = 'passed'
    Entries = $entries.Count
    DuplicateKeys = 0
    PlaceholderMismatches = 0
    StaticCandidates = $seen.Count
    UnmatchedStaticCandidates = @($missing.ToArray())
    CoverageScope = 'literal XAML attributes only; dynamic logs, reports, and guide paragraphs require separate review'
}
if ($ReportPath) {
    $json = [PSCustomObject]$report | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText([IO.Path]::GetFullPath($ReportPath), $json, (New-Object System.Text.UTF8Encoding($false)))
}
[PSCustomObject]$report
if ($missing.Count -gt 0 -and $FailOnMissingStatic) { throw "$($missing.Count) unmatched static localization candidates." }
