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
# Windows PowerShell 5.1 emits the whole JSON array as one pipeline object.
[object[]]$entries = $match.Groups[1].Value | ConvertFrom-Json -ErrorAction Stop
$placeholder = '(?<!\{)\{(\d+)(?:,-?\d+)?(?::[^{}]+)?\}(?!\})'
$catalog = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::Ordinal)
foreach ($entry in $entries) {
    $en = [string]$entry.en
    $zh = [string]$entry.zh
    if ([string]::IsNullOrWhiteSpace($en) -or [string]::IsNullOrWhiteSpace($zh)) { throw 'Empty translation entry.' }
    if ($catalog.ContainsKey($en)) { throw "Duplicate translation key: $en" }
    $catalog.Add($en, $zh)
    if (-not $en.Contains('{') -and -not $zh.Contains('{')) { continue }
    $enArgs = @([regex]::Matches($en, $placeholder) | ForEach-Object { $_.Groups[1].Value } | Sort-Object)
    $zhArgs = @([regex]::Matches($zh, $placeholder) | ForEach-Object { $_.Groups[1].Value } | Sort-Object)
    if (($enArgs -join ',') -cne ($zhArgs -join ',')) { throw "Placeholder mismatch: $en" }
    if ($enArgs.Count) {
        $max = [int](($enArgs | ForEach-Object { [int]$_ } | Measure-Object -Maximum).Maximum)
        if ($max -gt 30) { throw "Unexpected format parameter index: $en" }
        $argsForFormat = [object[]]@((0..$max) | ForEach-Object { "arg$_" })
        [void][string]::Format([Globalization.CultureInfo]::InvariantCulture, $en, $argsForFormat)
        [void][string]::Format([Globalization.CultureInfo]::InvariantCulture, $zh, $argsForFormat)
    }
}

# A translated pattern can have the right placeholders but still receive the wrong number
# of arguments. Inspect the call sites without running the rest of the application.
$formatCount = 0
$formats = $ast.FindAll({
    param($n)
    $n -is [System.Management.Automation.Language.BinaryExpressionAst] -and $n.Operator -eq 'Format'
}, $true)
foreach ($expr in $formats) {
    if (-not $expr.Left.Extent.Text.StartsWith('(Get-ZeroHookUiText ')) { continue }
    $pattern = $expr.Left.Pipeline.PipelineElements[0].CommandElements[1].Value
    if (-not $pattern) { continue }
    $index = -1
    foreach ($arg in [regex]::Matches($pattern, $placeholder)) {
        $index = [Math]::Max($index, [int]$arg.Groups[1].Value)
    }
    $given = if ($expr.Right -is [System.Management.Automation.Language.ArrayLiteralAst]) { $expr.Right.Elements.Count } else { 1 }
    if ($index + 1 -ne $given) { throw "Format argument count on line $($expr.Extent.StartLineNumber): $pattern" }
    $formatCount++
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

# Keep mixed literal/dynamic XAML labels from slipping past the static count.
$splitLabels = [regex]::Matches($text, '(?m)(?:^|\s)(Content|Header|Text|Title|ToolTip)="([^"\r\n]*\$[^"\r\n]*)"')
foreach ($m in $splitLabels) {
    $literal = $m.Groups[2].Value -replace '\$[\w:]+', ''
    if ($literal -match '[A-Za-z]{2,}') { throw "Separate the dynamic value from its translatable XAML text: $literal" }
}

# The keep dialog builds group labels and descriptions after loading the XAML.
$keepGroups = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -ceq 'Get-KeepChoiceGroups' }, $true)
if (-not $keepGroups) { throw 'Missing keep dialog groups.' }
$keepLabels = [regex]::Matches($keepGroups.Extent.Text, '(?:Label|Text)\s*=\s*(?:\(Get-ZeroHookUiText\s+)?(?:"([^"]+)"|''((?:[^'']|'''')+)'')')
if (-not $keepLabels.Count) { throw 'No keep dialog labels found.' }
foreach ($m in $keepLabels) {
    $key = if ($m.Groups[1].Success) { $m.Groups[1].Value } else { $m.Groups[2].Value.Replace("''", "'") }
    if ($key -cne 'Overwolf' -and -not $catalog.ContainsKey($key)) { throw "Missing keep dialog translation: $key" }
}

# Load only pure display helpers. Never dot-source the application or run system operations.
$functionNames = @(
    'Get-ZeroHookUiPreference', 'Get-ZeroHookUiCulture', 'Get-ZeroHookUiText',
    'Convert-ZeroHookUiXml', 'Convert-ZeroHookUiXaml', 'Get-ZeroHookStateText', 'Get-ZeroHookBadgeText',
    'Get-ZeroHookReapplyReasonText', 'ConvertTo-ZeroHookChangeText', 'Get-ZeroHookUpdateErrorText',
    'Get-ZeroHookDpcNoteTag', 'ConvertTo-ZeroHookDpcDisplayText',
    'Get-PatchNotes', 'Split-PatchNoteTitle', 'Get-PatchNotePreview',
    'Build-AutoRunOffWarningText', 'Get-HookDiskStateDisplay', 'Get-ZeroHookVbsSummary'
)
$functions = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)
foreach ($name in $functionNames) {
    $fn = @($functions | Where-Object { $_.Name -ceq $name })
    if ($fn.Count -ne 1) { throw "Expected exactly one function named $name." }
    . ([scriptblock]::Create($fn[0].Extent.Text))
}
function Read-ZeroHookSettings { return [PSCustomObject]@{ UiLanguage = $Script:TestLanguage } }
function Reset-TestLocale([string]$Language) {
    $Script:TestLanguage = $Language
    $Script:ZhUiCulture = $null
    $Script:ZhUiCatalog = $null
    $Script:ZhChangeFormats = $null
}
Reset-TestLocale 'zh-CN'
if ((Get-ZeroHookUiCulture) -cne 'zh-CN') { throw 'Chinese selection failed.' }
if ((Get-ZeroHookUiText 'Block Everything') -cne $catalog['Block Everything']) { throw 'Chinese translation failed.' }
if ((Get-ZeroHookUiText 'untranslated-test-key') -cne 'untranslated-test-key') { throw 'English fallback failed.' }
$sample = '<Window xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"><Button x:Name="KeepName" Content="Block Everything" Tag="Block Everything" ToolTip="Choose items that must never be blocked"/><RadioButton Content="Restore Everything"/><TextBlock><Run Text="Block Everything"/><Run Text="{Binding Name}"/></TextBlock></Window>'
[xml]$localized = Convert-ZeroHookUiXaml $sample
$button = $localized.DocumentElement.SelectSingleNode('Button')
if ($button.GetAttribute('Content') -cne $catalog['Block Everything']) { throw 'XAML translation failed.' }
if ($button.GetAttribute('Tag') -cne 'Block Everything' -or $button.GetAttribute('Name','http://schemas.microsoft.com/winfx/2006/xaml') -cne 'KeepName') { throw 'Non-display XAML attribute changed.' }
if ($localized.SelectSingleNode('//RadioButton').GetAttribute('Content') -cne $catalog['Restore Everything']) { throw 'Radio button translation failed.' }
if ($localized.SelectSingleNode('//Run[1]').GetAttribute('Text') -cne $catalog['Block Everything']) { throw 'Inline text translation failed.' }
if ($localized.SelectSingleNode('//Run[2]').GetAttribute('Text') -cne '{Binding Name}') { throw 'Binding changed.' }

$historyLine = 'SETTINGS | Block Steam Fossilize set to True.'
$expectedLine = $catalog['SETTINGS'] + ' | ' + ($catalog['Block Steam Fossilize set to {0}.'] -f $catalog['True'])
if ((ConvertTo-ZeroHookChangeText $historyLine) -cne $expectedLine) { throw 'Change history translation failed.' }
$identity = 'C:\Games\Sample (1)\Game.exe'
if ((ConvertTo-ZeroHookChangeText $identity) -cne $identity) { throw 'An executable path changed.' }
if ((Get-ZeroHookBadgeText '[09:15:31] [BLOCKED] ') -cne ('[09:15:31] ' + $catalog['[BLOCKED] '])) { throw 'Timestamped badge translation failed.' }
$updateError = 'GitHub returned unexpected HTTP status 503.'
if ((Get-ZeroHookUpdateErrorText $updateError) -cne ($catalog['GitHub returned unexpected HTTP status {0}.'] -f 503)) { throw 'Update error translation failed.' }
$dpcLine = 'Note (Device drivers): nvlddmkm.sys'
$dpcExpected = ($catalog['Note ({0}):'] -f $catalog['Device drivers']) + ' nvlddmkm.sys'
if ((ConvertTo-ZeroHookDpcDisplayText $dpcLine) -cne $dpcExpected) { throw 'DPC note translation failed.' }
# Exercise every journal template with recognizable values and literal, non-localizable names.
$historyCount = 0
foreach ($key in $Script:ZhChangeKeys) {
    $parameters = [object[]]@(0..9 | ForEach-Object { "v$_" })
    $line = $key -f $parameters
    $expectedLine = $catalog[$key] -f $parameters
    if ((ConvertTo-ZeroHookChangeText $line) -cne $expectedLine) { throw "History format failed: $key" }
    $historyCount++
}
if (-not $historyCount) { throw 'No change history formats were checked.' }
# Exercise the real built-in notes, including escaped PowerShell strings and localized previews.
$noteCount = 0
$notes = @(Get-PatchNotes)
foreach ($release in $notes) {
    if (-not $catalog.ContainsKey([string]$release.Date)) { throw "Missing release date: $($release.Date)" }
    foreach ($section in $release.Sections.Keys) {
        foreach ($raw in $release.Sections[$section]) {
            if (-not $raw) { continue }
            if (-not $catalog.ContainsKey($raw)) { throw "Missing patch note in v$($release.Version): $raw" }
            $translated = Get-ZeroHookUiText $raw
            $parts = @(Split-PatchNoteTitle $translated)
            if ($parts.Count -ne 2 -or -not $parts[1]) { throw "Empty patch note: $translated" }
            $preview = Get-PatchNotePreview $parts[1]
            if (-not $preview -or $preview.Length -gt $parts[1].Length) { throw "Invalid patch preview: $translated" }
            $noteCount++
        }
    }
}
$sampleArgs = @{
    Scope = 'SelectedOnly'; SelectedCount = 2; HasLauncherReapply = $true; LauncherWatchText = 'Steam, Discord'
    RgbProtectorOn = $true; OcAutoCloseNames = @('MSI Afterburner', 'EVGA Precision X1')
    AutoInstallUpdatesOn = $true; InterruptReapplyOn = $true; OtherAccountCount = 2
}
$autoText = Build-AutoRunOffWarningText @sampleArgs
if (-not $autoText.Contains($catalog['items']) -or -not $autoText.Contains('ZeroHook_LauncherReapply') -or
    -not $autoText.Contains('MSI Afterburner') -or $autoText -match 're-apply|blocked items?|\{\d+\}') { throw 'Auto-Run warning is incomplete.' }
$diskState = Get-HookDiskStateDisplay -State 'BLOCKED'
if ($diskState.Color -ne 'Yellow' -or $diskState.Text -cne $catalog['  [BLOCKED ON DISK - restart game to unload]']) { throw 'Disk status label or color changed.' }
$vbs = [PSCustomObject]@{ Available=$true; VbsStatusText='running'; HvciStatusText='ON'; SummaryText='VBS running | Memory integrity (HVCI): ON' }
if ((Get-ZeroHookVbsSummary $vbs) -cne ($catalog['VBS {0} | Memory integrity (HVCI): {1}'] -f $catalog['running'], $catalog['ON'])) { throw 'VBS state label failed.' }
$device = 'Sample USB Host'
$reason = 'the driver version of [USB] ' + $device + ' could not be read'
if ((Get-ZeroHookReapplyReasonText $reason) -cne ($catalog['the driver version of [{0}] {1} could not be read'] -f 'USB', $device)) { throw 'Device status label failed.' }
Reset-TestLocale 'en-US'
if ((Build-AutoRunOffWarningText @sampleArgs) -notmatch '2 selected blocked items' -or
    (Get-ZeroHookVbsSummary $vbs) -cne $vbs.SummaryText -or
    (Get-ZeroHookReapplyReasonText $reason) -cne $reason) { throw 'English dynamic text changed.' }
if ((Get-ZeroHookUiText 'Block Everything') -cne 'Block Everything') { throw 'English selection failed.' }
if ((Convert-ZeroHookUiXaml $sample) -cne $sample) { throw 'English XAML must be unchanged.' }
foreach ($line in @($historyLine, $updateError, $dpcLine, '[09:15:31] [BLOCKED] ')) {
    if ((ConvertTo-ZeroHookChangeText $line) -cne $line -or (Get-ZeroHookUpdateErrorText $line) -cne $line -or
        (ConvertTo-ZeroHookDpcDisplayText $line) -cne $line -or (Get-ZeroHookBadgeText $line) -cne $line) { throw "English text changed: $line" }
}
Reset-TestLocale 'Auto'
$expectedAuto = if ([Globalization.CultureInfo]::CurrentUICulture.Name -match '^zh-(CN|SG|Hans)(-|$)') { 'zh-CN' } else { 'en-US' }
if ((Get-ZeroHookUiCulture) -cne $expectedAuto) { throw 'Automatic locale selection failed.' }

$report = [ordered]@{
    Source = $sourcePath
    Parser = 'passed'
    LocaleSmoke = 'passed'
    Entries = $catalog.Count
    HistoryFormats = $historyCount
    PatchNotes = $noteCount
    Releases = $notes.Count
    DuplicateKeys = 0
    PlaceholderMismatches = 0
    FormatCalls = $formatCount
    StaticCandidates = $seen.Count
    UnmatchedStaticCandidates = @($missing.ToArray())
    CoverageScope = 'literal XAML plus built-in release notes, journal formats and representative dynamic messages'
}
if ($ReportPath) {
    $json = [PSCustomObject]$report | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText([IO.Path]::GetFullPath($ReportPath), $json, (New-Object System.Text.UTF8Encoding($false)))
}
[PSCustomObject]$report
if ($missing.Count -gt 0 -and $FailOnMissingStatic) { throw "$($missing.Count) unmatched static localization candidates." }
