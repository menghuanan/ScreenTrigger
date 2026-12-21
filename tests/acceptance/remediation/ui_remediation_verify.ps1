# Run one isolated WinUI scenario, preserving its own catalog and observations.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string]$Seed,
    [Parameter(Mandatory)][string]$Case,
    [Parameter(Mandatory)][string]$Output,
    [string]$Contract,
    [ValidateSet("targets","actions")][string]$Suite
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
. (Join-Path $PSScriptRoot '../winui_dialog.ps1')
Add-Type -Path (Join-Path $PSScriptRoot '../../../tools/probes/windows/PickerFixture.cs')
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class UiRemProbe {
    [DllImport("kernel32.dll", SetLastError=true)] public static extern bool GetExitCodeProcess(IntPtr process, out int code);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
}
'@

$ae = [Windows.Automation.AutomationElement]
$scope = [Windows.Automation.TreeScope]::Descendants
$exeFile = Get-Item -LiteralPath $Exe
if (Test-Path -LiteralPath $Output) { throw "Use a fresh output directory" }
$folder = New-Item -ItemType Directory -Path $Output -Force
$seedSummary = Get-Content (Join-Path $Seed 'seed_summary.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$dataDir = (Resolve-Path (Join-Path $Seed 'data')).Path
$env:SCREENTRIGGER_DATA_DIR = $dataDir
$env:SIDECAR_DATA_DIR = $dataDir
$env:ST_IPC_TRACE = '1'
if (!$env:SIDECAR_PYTHON) { $env:SIDECAR_PYTHON = (Resolve-Path '.venv/Scripts/python.exe').Path }
$env:PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK = 'True'

$stdoutLog = Join-Path $folder.FullName 'ui_stdout.log'
$stderrLog = Join-Path $folder.FullName 'ui_ipc_trace.log'
$record = [ordered]@{
    exe = $exeFile.FullName
    started = (Get-Date).ToString('o')
    os = [Environment]::OSVersion.Version.ToString()
    desktop_mode = 'exebox_isolated_uia_unlocked'
    scenario = $Case
    unobserved = @()
    steps = @()
    checks = [ordered]@{}
}

function Observe($name, $detail) {
    $entry = [ordered]@{ step = $name; detail = $detail; time = (Get-Date).ToString('o') }
    $record.steps += $entry
    Write-Output "$name : $detail" | Out-Host
}

function Find-AppMainWindow {
    $cond = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $script:app.Id),
        [Windows.Automation.PropertyCondition]::new($ae::ClassNameProperty, 'WinUIDesktopWin32WindowClass')
    )
    return $ae::RootElement.FindFirst([Windows.Automation.TreeScope]::Children, $cond)
}

function Wait-For([scriptblock]$pred, [string]$label, [int]$timeoutSec = 35) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($script:app.HasExited) { throw "App exited ($($script:app.ExitCode)) waiting for $label" }
        try { if ($v = & $pred) { return $v } } catch [Windows.Automation.ElementNotAvailableException] {} catch [Windows.Automation.ElementNotEnabledException] {} catch [System.Runtime.InteropServices.COMException] {}
        Start-Sleep -Milliseconds 80
    } while ($sw.Elapsed.TotalSeconds -lt $timeoutSec)
    throw "Timeout waiting for $label"
}

function Find-Id([string]$id) { $script:root.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty, $id)) }
function Find-Name([string]$name) { $script:root.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($ae::NameProperty, $name)) }
function Control([string]$id) { Wait-For { Find-Id $id } "control $id" }
function Click-El($el) {
    $inv = $null
    if ($el.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$inv)) { $inv.Invoke(); return }
    $tog = $null
    if ($el.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$tog)) { $tog.Toggle(); return }
    $sel = $null
    if ($el.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$sel)) { $sel.Select(); return }
    throw "Element $($el.Current.AutomationId) / $($el.Current.Name) has no click pattern"
}
function Click-Id([string]$id) { Click-El (Wait-For { $e = Find-Id $id; if ($e -and $e.Current.IsEnabled) { $e } } "$id enabled") }
function Click-Name([string]$name) { Click-El (Wait-For { $e = Find-Name $name; if ($e -and $e.Current.IsEnabled) { $e } } "$name enabled") }
function Navigate-To([string]$id) { (Control $id).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Set-Value($el, [string]$val) {
    $vp = $null
    if ($el.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern, [ref]$vp)) {
        $vp.SetValue($val)
        return
    }
    throw "Element has no ValuePattern"
}
function Set-IdValue([string]$id, [string]$val) { Set-Value (Control $id) $val }
function Read-IdValue([string]$id) { (Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Select-Combo($combo, [string]$itemName) {
    $exp = $combo.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    $exp.Expand()
    Start-Sleep -Milliseconds 150
    $item = Wait-For {
        $it = $combo.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($ae::NameProperty, $itemName))
        if ($it) { return $it }
        $script:root.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($ae::NameProperty, $itemName))
    } "combo item $itemName"
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    try { $exp.Collapse() } catch {}
}
function Screenshot([string]$name) {
    $hwnd = [IntPtr]$script:root.Current.NativeWindowHandle
    $sz = $script:root.Current.BoundingRectangle
    $bmp = [Drawing.Bitmap]::new([int]$sz.Width, [int]$sz.Height)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $dc = $g.GetHdc()
    try { [void][UiRemProbe]::PrintWindow($hwnd, $dc, 2) }
    finally { $g.ReleaseHdc($dc); $g.Dispose() }
    try { $bmp.Save((Join-Path $folder.FullName "$name.png"), [Drawing.Imaging.ImageFormat]::Png) }
    finally { $bmp.Dispose() }
}
function Pick-NativeFile([string]$triggerId, [string]$filePath) {
    if ($triggerId -eq "LabImportImage") { Click-Id $triggerId } else { Click-Name $triggerId }
    $hwnd = [IntPtr]$script:root.Current.NativeWindowHandle
    $picker = Wait-For {
        $owned = $script:root.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($ae::ClassNameProperty, '#32770'))
        if ($owned) { return $owned }
        $ae::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $_.Current.ClassName -eq '#32770' -and [OwnedWindow]::GetWindow([IntPtr]$_.Current.NativeWindowHandle, 4) -eq $hwnd } |
            Select-Object -First 1
    } 'native file picker'
    $dh = [IntPtr]$picker.Current.NativeWindowHandle
    if ($filePath -and ![OwnedWindow]::SetFilename($dh, $filePath)) { throw "Cannot set picker path" }
    $button = if ($filePath) { 1 } else { 2 }
    if (![OwnedWindow]::PostMessage($dh, 273, [IntPtr]$button, [IntPtr]::Zero)) { throw "Picker command failed" }
    $null = Wait-For { -not ($ae::RootElement.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.PropertyCondition]::new($ae::ClassNameProperty, '#32770')) | Where-Object { [IntPtr]$_.Current.NativeWindowHandle -eq $dh }) } 'file picker closed'
}

$verifierPy = Join-Path $PSScriptRoot 'verify_ui_catalog.py'
function Read-CatalogJson {
    $text = & $env:SIDECAR_PYTHON -B $verifierPy $dataDir read
    if ($LASTEXITCODE) { throw 'Catalog read failed' }
    return $text
}

function Assert-Catalog([string]$label, [string[]]$arguments) {
    $actual = & $env:SIDECAR_PYTHON -B $verifierPy $dataDir @arguments
    if ($LASTEXITCODE) { throw "Catalog mismatch at $label" }
    $record.checks[$label] = $actual
    Observe $label 'Stored fields checked against seed'
}

function Set-Switch($id, [bool]$on) {
    $ready = Wait-For { $el = Find-Id $id; if ($el -and $el.Current.IsEnabled) { $el } } "$id enabled"
    $toggle = $ready.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    if (($toggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::On) -ne $on) { $toggle.Toggle() }
    $null = Wait-For {
        $el = Find-Id $id
        if ($el -and $el.Current.IsEnabled) {
            $live = $el.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
            ($live.Current.ToggleState -eq [Windows.Automation.ToggleState]::On) -eq $on
        }
    } "$id switched to $on"
}

function Find-OfType($container, $kind, $name) {
    $condition = [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, $kind)
    $container.FindAll($scope, $condition) | Where-Object { $_.Current.Name -eq $name } | Select-Object -First 1
}

function Named-Combo($name) {
    Wait-For { Find-OfType $script:root ([Windows.Automation.ControlType]::ComboBox) $name } $name
}

function Set-Field($name, $value) {
    $el = Wait-For {
        $edit = Find-OfType $script:root ([Windows.Automation.ControlType]::Edit) $name
        if ($edit) { return $edit }
        $box = Find-Name $name
        if ($box) { $box.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [Windows.Automation.ControlType]::Edit)) }
    } $name
    $el.SetFocus()
    Set-Value $el $value
}

function Open-Script($row) {
    Click-Id "Edit_$($row.id)"
    $null = Wait-For { (Read-IdValue 'ScriptName') -eq $row.name } $row.name
}

function Save-Script($row, $revision) {
    Click-Id 'SaveScript'
    $null = Wait-For { Find-Id "Edit_$($row.id)" } 'returned to script list'
    $null = Wait-For { ((Read-CatalogJson | ConvertFrom-Json).scripts | Where-Object id -eq $row.id).revision -eq $revision } "script revision $revision"
}

function Test-Properties {
    Navigate-To 'NavScripts'
    $row = $seedSummary.s055
    foreach ($phase in 'policy','parameter','hotkey','cancel') {
        Open-Script $row
        Click-Id 'ScriptProperties'
        $null = Wait-For { Find-Name '脚本属性与元数据' } 'properties'
        switch ($phase) {
            'policy' { Set-Field '最小延时 (ms)' '35' }
            'parameter' {
                $edits = $script:root.FindAll($scope, [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
                $field = $edits | Where-Object {
                    $vp = $null
                    $_.TryGetCurrentPattern([Windows.Automation.ValuePattern]::Pattern,[ref]$vp) -and $vp.Current.Value -eq 'before'
                } | Select-Object -First 1
                if (!$field) { throw 'Missing p_edit default' }
                Set-Value $field 'after_single'
            }
            'hotkey' { Select-Combo (Named-Combo '窗口内运行快捷键（仅限窗口激活且焦点不在输入框时）') 'F9' }
            'cancel' { Set-Field '最小延时 (ms)' '41' }
        }
        if ($phase -eq 'cancel') {
            Click-Id 'CloseButton'
            $null = Wait-For { -not (Find-Name '脚本属性与元数据') } 'cancel properties'
            Click-Id 'BackScripts'
            $null = Wait-For { Find-Id "Edit_$($row.id)" } 'returned without changes'
        } else {
            Click-Id 'PrimaryButton'
            $null = Wait-For { -not (Find-Name '脚本属性与元数据') } 'properties applied'
            Save-Script $row (@{policy=3;parameter=4;hotkey=5}[$phase])
        }
        $expect = switch ($phase) {
            'policy' { '3','F8','35','before' }
            'parameter' { '4','F8','35','after_single' }
            default { '5','F9','35','after_single' }
        }
        Assert-Catalog $phase (@('properties') + $expect)
    }
}

function List-Items($id) {
    $list = Find-Id $id
    if (!$list) { return }
    $list.FindAll($scope, [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem))
}

function Item-Text($item) {
    $labels = $item.FindAll($scope, [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
    $item.Current.Name + ' ' + (($labels | ForEach-Object { $_.Current.Name }) -join ' ')
}

function Select-Row($listId, $pattern) {
    # Query the live container on each poll. WinUI rebuilds rows after a selection.
    $null = Wait-For {
        $item = List-Items $listId | Where-Object { (Item-Text $_) -match $pattern } | Select-Object -First 1
        if ($item) {
            if (!$item.Current.IsEnabled) { return }
            $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            return $true
        }
    } "$listId : $pattern"
}

function Assert-CurrentLuaSyntax([string]$phaseName) {
    $sourceBefore = Read-IdValue 'ScriptSource'
    if ([string]::IsNullOrWhiteSpace($sourceBefore)) { throw "Empty Lua source at $phaseName" }
    if (!$record.Contains('syntax_checks')) { $record['syntax_checks'] = @() }
    $check = [ordered]@{ phase=$phaseName; started=(Get-Date).ToString('o'); status='WAITING' }
    $record['syntax_checks'] += $check
    $previous = Find-Id 'ScriptSyntaxResult'
    if ($previous -and $previous.Current.Name -eq '语法检查通过') { throw "Stale syntax success at $phaseName" }
    Click-Id 'CheckLua'
    $null = Wait-For {
        if (Find-Name '是否保存并退出？') {
            $check['unexpected_prompt'] = (Get-Date).ToString('o')
            throw "Unexpected save prompt during syntax check at $phaseName"
        }
        $feedback = Find-Id 'ScriptSyntaxResult'
        if (!$feedback -or $feedback.Current.IsOffscreen) { return }
        $message = $feedback.Current.Name
        if (!$message) { return }
        $check['message'] = $message
        if ($message -match '^第 \d+ 行') { throw "Lua validation failed at $phaseName - $message" }
        $message -ceq '语法检查通过'
    } "syntax valid ($phaseName)"
    if ((Read-IdValue 'ScriptSource') -cne $sourceBefore) { throw "Changed Lua source at $phaseName" }
    $check['unchanged'] = $true
    $check['status'] = 'PASS'
    $check['finished'] = (Get-Date).ToString('o')
}

function Test-Assembly {
    Navigate-To 'NavScripts'
    $row = $seedSummary.s049
    $rev = $row.revision
    foreach ($phase in 'add','change','remove') {
        Open-Script $row
        Set-Switch 'ScriptMode' $false
        Select-Row 'AssemblySteps' '鼠标点击|click_at'
        Click-Id 'EditStep'
        $panel = Wait-For {
            $script:root.FindAll($scope,[Windows.Automation.PropertyCondition]::new($ae::NameProperty, '单步拟人策略（高级）')) |
                Where-Object { $pat=$null; $_.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$pat) } |
                Select-Object -First 1
        } 'policy panel'
        $exp = $panel.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($exp.Current.ExpandCollapseState -eq 'Collapsed') { $exp.Expand() }
        $mode = Named-Combo '前置随机延时 (delay_ms)'
        if ($phase -eq 'remove') { Select-Combo $mode '继承脚本/全局策略' }
        else {
            if ($phase -eq 'add') { Select-Combo $mode '自定义' }
            Set-Field '最小延时 (ms)' (@{add='15';change='25'}[$phase])
            Set-Field '最大延时 (ms)' (@{add='45';change='60'}[$phase])
        }
        Click-Id 'PrimaryButton'
        $null = Wait-For { -not (Find-Name '单步拟人策略（高级）') } 'step applied'
        Set-Switch 'ScriptMode' $true
        Assert-CurrentLuaSyntax $phase
        $rev++
        Save-Script $row $rev
        Assert-Catalog $phase @('assembly',"$rev",$phase)
        Open-Script $row
        Set-Switch 'ScriptMode' $true
        $expected = ($record.checks[$phase] | ConvertFrom-Json).source
        $reopened = Read-IdValue 'ScriptSource'
        if (($reopened -replace '\r\n?',"`n") -cne ($expected -replace '\r\n?',"`n")) {
            throw 'Reopened Lua differs from committed source'
        }
        Click-Id 'BackScripts'
    }
    # Managed variables are syntax-checked and reopened without executing the fixture's input.
    Open-Script $row
    Set-Switch 'ScriptMode' $false
    Click-Id 'AddStep_保存识别结果'
    Set-IdValue 'VariableDisplay' '确定按钮'
    Set-IdValue 'VariableName' 'buttonResult'
    Set-IdValue 'VariableInput' '确定'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'VariableName') } 'result variable added'
    Click-Id 'AddStep_比较与逻辑'
    Set-IdValue 'VariableName' 'highScore'
    Select-Combo (Named-Combo '操作') '大于等于'
    Set-IdValue 'VariableInput' 'buttonResult.matches[1].confidence'
    Set-IdValue 'VariableRight' '0.9'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'VariableName') } 'comparison added'
    Set-Switch 'ScriptMode' $true
    $source = Read-IdValue 'ScriptSource'
    if ([regex]::Matches($source,'find_text_v2\(').Count -ne 1 -or $source -notmatch 'local highScore =') {
        throw 'Missing variable or duplicated OCR'
    }
    Assert-CurrentLuaSyntax 'variables'
    Save-Script $row ($rev + 1)
    Open-Script $row
    Set-Switch 'ScriptMode' $true
    if ((Read-IdValue 'ScriptSource') -cne $source) { throw 'Managed source changed after reopening' }
    Set-Switch 'ScriptMode' $false
    Select-Row 'AssemblySteps' 'highScore'
    Click-Id 'EditStep'
    if ((Read-IdValue 'VariableInput') -cne 'buttonResult.matches[1].confidence') { throw 'Variable path lost' }
    Screenshot 'managed-fields'
    Click-Id 'CloseButton'
    Click-Id 'BackScripts'
    Observe 'variables' 'One find_text_v2 call, saved comparison and reopened field path'
}

function Scroll-AssemblyList([double]$percent) {
    $list = Find-Id 'AssemblySteps'
    if (!$list) { return }
    $sp = $null
    if ($list.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$sp) -and $sp.Current.VerticallyScrollable) {
        $sp.SetScrollPercent([Windows.Automation.ScrollPattern]::NoScroll, $percent)
        Start-Sleep -Milliseconds 60
    }
}

# Observe only. Selecting or setting focus here would hide a failed restore.
function Wait-AssemblyFocus([string]$phase, [int]$original = 0) {
    $sample = [ordered]@{ polls = 0; matched = $false }
    $record.assembly_navigation[$phase] = $sample
    Wait-For {
        $sample.polls++
        $sample.time = (Get-Date).ToString('o')
        $sample.row = $null
        $sample.chain = @()
        $sample.in_list = $false
        $sample.foreground = [UiRemProbe]::GetForegroundWindow() -eq [IntPtr]$script:root.Current.NativeWindowHandle
        $node = $ae::FocusedElement
        $sample.owned = $null -ne $node -and $node.Current.ProcessId -eq $script:app.Id
        $list = Find-Id 'AssemblySteps'
        if (!$list) { return }
        $focusedRow = $null
        # Same RawView ancestry check as Test-OwnedFocus, bound to this live ListView.
        while ($node -and $node.Current.ProcessId -eq $script:app.Id) {
            $sample.chain += "$($node.Current.ControlType.ProgrammaticName)/$($node.Current.AutomationId)"
            if ([Windows.Automation.Automation]::Compare($node, $list)) {
                $sample.in_list = $true
                break
            }
            if ($node.Current.ControlType -eq [Windows.Automation.ControlType]::ListItem) { $focusedRow = $node }
            $node = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($node)
        }
        $selected = @((List-Items 'AssemblySteps') | Where-Object {
            !$_.Current.IsOffscreen -and $_.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
        })
        if ($selected.Count -ne 1) { return }
        $row = $selected[0]
        $labels = $row.FindAll($scope, [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty, [Windows.Automation.ControlType]::Text))
        if (!$labels.Count -or $labels[0].Current.Name -notmatch '^[0-9]+$') { return }
        $sample.row = [int]$labels[0].Current.Name
        $text = Item-Text $row
        $sample.collapsed = $text -match '已折叠'
        $sample.loop = $text -match '定次循环.*4 次'
        $sample.marker = $text -match 'manualMarker'
        if (!$sample.foreground -or !$sample.owned -or !$sample.in_list) { return }
        if ($focusedRow -and ![Windows.Automation.Automation]::Compare($focusedRow, $row)) { return }
        if (!$focusedRow -and ![Windows.Automation.Automation]::Compare($ae::FocusedElement, $list)) { return }
        $sample.matched = switch ($phase) {
            'collapse' { $sample.loop -and $sample.collapsed }
            'expand' { $sample.loop -and !$sample.collapsed -and $sample.row -eq $original }
            'duplicate' { $sample.loop -and !$sample.collapsed -and $sample.row -gt $original }
            'home' { $sample.row -eq 1 -and $sample.marker }
        }
        if ($sample.matched) { return $sample.row }
    } "selected AssemblySteps row and keyboard focus after $phase"
}

function Find-AssemblyRow([scriptblock]$matcher, [string]$label) {
    $found = $null
    $hit = Wait-For {
        $items = @(List-Items 'AssemblySteps')
        $cand = $items | Where-Object $matcher | Select-Object -Last 1
        if ($cand -and $cand.Current.IsEnabled) { return $cand }
        foreach ($pct in 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100) {
            Scroll-AssemblyList $pct
            $items = @(List-Items 'AssemblySteps')
            $cand = $items | Where-Object $matcher | Select-Object -Last 1
            if ($cand -and $cand.Current.IsEnabled) { return $cand }
        }
        return $null
    } "assembly row $label"
    $hit.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 60
    return $hit
}

function Select-TopEnd {
    # A non-container at depth zero always routes insertion to the root.
    Scroll-AssemblyList 0
    $null = Find-AssemblyRow { (Item-Text $_) -match '保存.*flowMode' } 'root variable'
}

function Get-FlowSourceSha256([string]$path) {
    # Use the same byte-oriented hashing as installer_long_paths.ps1 on Windows PowerShell.
    $hasher = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [IO.File]::ReadAllBytes($path)
        return [BitConverter]::ToString($hasher.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant()
    } finally { $hasher.Dispose() }
}

function Save-FlowRevision([int]$revision, [string]$file, [string]$expected, [string]$scriptName='Phase2Flow16Cards') {
    Click-Id 'SaveScript'
    $row = Wait-For {
        $r = (Read-CatalogJson | ConvertFrom-Json).scripts | Where-Object name -eq $scriptName | Select-Object -First 1
        if ($r -and $r.revision -eq $revision -and (Find-Id "Edit_$($r.id)")) { return $r }
    } "saved revision $revision"
    $source = Join-Path $dataDir $row.source_path
    $dest = Join-Path $folder.FullName $file
    [IO.File]::WriteAllBytes($dest, [IO.File]::ReadAllBytes($source))
    if ((Get-FlowSourceSha256 $dest) -ne $row.source_sha256 -or
        ([IO.File]::ReadAllText($dest) -replace '\r\n?', "`n") -cne ($expected -replace '\r\n?', "`n")) {
        throw "Catalog or saved text mismatch at $revision"
    }
    return $row
}

function Edit-FlowField($pattern, $field, $value) {
    $null = Find-AssemblyRow { (Item-Text $_) -match $pattern } $pattern
    Click-Id 'EditStep'
    Set-IdValue $field $value
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id $field) -and (Find-Id 'AssemblySteps').Current.IsEnabled } "edited $field"
}

function Test-StageSources {
    Navigate-To 'NavScripts'
    foreach ($part in 'child', 'parent', 'legacy') {
        $expectedFile = Join-Path $folder.FullName "$part.lua"
        if ($part -eq 'legacy') {
            $original = $seedSummary.recording
            $scriptName = $original.name
            $recording = Join-Path $folder.FullName 'recording.lua'
            [IO.File]::Copy((Join-Path $dataDir $original.source_path), $recording)
            if ($original.revision -ne 1 -or (Get-FlowSourceSha256 $recording) -ne $original.source_sha256) {
                throw 'Original recording revision or hash mismatch'
            }
            & dotnet $Contract flow-legacy $folder.FullName
            if ($LASTEXITCODE) { throw 'Cannot validate legacy edit' }
            Open-Script $original
            Set-Switch 'ScriptMode' $false
            $null = Find-AssemblyRow { (Item-Text $_) -match '录制点击' } 'original recording'
            Set-Switch 'ScriptMode' $true
            $text = Read-IdValue 'ScriptSource'
            if (($text -replace '\r\n?', "`n") -cne ([IO.File]::ReadAllText($recording) -replace '\r\n?', "`n")) {
                throw 'Original recording did not open intact'
            }
            Set-IdValue 'ScriptSource' ("-- 手改无关行`n" + $text.Replace('wait(0.05)', 'wait(0.06)'))
            Set-Switch 'ScriptMode' $false
            $pattern = '录制点击'
            $revision = 2
        } else {
            if ($part -eq 'child') {
                & dotnet $Contract flow-child $folder.FullName
                $query = '完成'
            } else {
                & dotnet $Contract flow-parent $folder.FullName ($record.checks['child'].script_id)
                $query = '确定'
            }
            if ($LASTEXITCODE) { throw "Cannot generate $part" }
            $scriptName = "Phase2Window-$part"
            Click-Id 'NewScript'
            $null = Wait-For { Find-Id 'ScriptName' } 'new script editor opened'
            Set-IdValue 'ScriptName' $scriptName
            Set-Switch 'ScriptMode' $true
            Set-IdValue 'ScriptSource' ([IO.File]::ReadAllText((Join-Path $folder.FullName "$part.draft.lua")))
            Set-Switch 'ScriptMode' $false
            Edit-FlowField 'OCR 文字定位.*待编辑定位' 'FlowOcrText' $query
            $pattern = "OCR 文字定位.*$query"
            $revision = 1
        }
        $null = Find-AssemblyRow { (Item-Text $_) -match $pattern } "edited $part"
        $expected = [IO.File]::ReadAllText($expectedFile)
        $saved = Save-FlowRevision $revision "$part-saved.lua" $expected $scriptName
        if ((Get-FlowSourceSha256 $expectedFile) -ne $saved.source_sha256 -or
            ($part -eq 'legacy' -and $saved.id -ne $original.id)) {
            throw "Unexpected source bytes or identity for $part"
        }
        Open-Script $saved
        Set-Switch 'ScriptMode' $true
        if (((Read-IdValue 'ScriptSource') -replace '\r\n?', "`n") -cne ($expected -replace '\r\n?', "`n")) {
            throw "Reopened source changed for $part"
        }
        Set-Switch 'ScriptMode' $false
        $null = Find-AssemblyRow { (Item-Text $_) -match $pattern } "reopened $part"
        Click-Id 'BackScripts'
        $record.checks[$part] = [ordered]@{
            script_id = $saved.id
            revision = $saved.revision
            sha256 = $saved.source_sha256
            reopened = $true
        }
        Observe $part "Edited and reopened $scriptName revision $revision"
    }
}

function Test-AutomationForms {
    Navigate-To 'NavScripts'
    Click-Id 'NewScript'
    if ($Suite -eq 'targets') {
        $scriptName = 'Targets093To101'
        $ops = @('batch','priority','positions','page','relative','targetClick','capture','ocr','png','release')
        $apis = @('find_targets_v2','priority_target_v2','find_positions_v2','next_positions_v2','find_relative_v2',
                  'click_target_v2','capture_screen_v2','ocr_v2','save_png','release_image')
        $editName = '相对位置识别'
    } elseif ($Suite -eq 'actions') {
        $scriptName = 'Actions102To110'
        $ops = @('pointer','move','sequence')
        $apis = @('get_mouse_position','move_to','press_key')
        $editName = '相对移动'
    } else { throw 'Select one automation suite' }
    Set-IdValue 'ScriptName' $scriptName
    Set-Switch 'ScriptMode' $false
    foreach ($op in $ops) {
        Click-Id "AddStep_Automation_$op"
        if ($op -in @('batch','priority')) {
            foreach ($target in @('#1　T056-MultiLeaf','#2　T054-SlowScale')) {
                Select-Combo (Control 'AutomationAvailable') $target
                Click-Id 'AutomationOrder添加'
            }
        }
        if ($op -eq 'positions') { Select-Combo (Control 'AutomationMode') '全部（分页）' }
        if ($op -eq 'page') { Select-Combo (Control 'AutomationInput') 'vpositions' }
        if ($op -in @('ocr','png','release')) { Select-Combo (Control 'AutomationInput') 'vcapture' }
        if ($op -in @('batch','priority','positions','page','relative','targetClick','capture','ocr','pointer')) {
            Set-IdValue 'AutomationResult' "v$op"
        }
        if ($op -in @('relative','move')) { Set-IdValue 'AutomationX' '-12' }
        Click-Id 'PrimaryButton'
        $null = Wait-For { !(Find-Id 'PrimaryButton') -and (Find-Id 'AssemblySteps').Current.IsEnabled } "added $op"
        $null = Wait-For { Test-OwnedFocus 'AssemblySteps' } "focus after $op"
    }
    Set-Switch 'ScriptMode' $true
    Assert-CurrentLuaSyntax 'automation'
    $source = Read-IdValue 'ScriptSource'
    foreach ($api in $apis) {
        if (!$source.Contains($api)) { throw "Missing $api" }
    }
    $row = Save-FlowRevision 1 'automation.lua' $source $scriptName
    Open-Script $row
    Set-Switch 'ScriptMode' $false
    $null = Find-AssemblyRow { (Item-Text $_) -match $editName } $editName
    Click-Id 'EditStep'
    if ((Read-IdValue 'AutomationX') -cne '-12') { throw 'Negative offset lost' }
    Screenshot "automation-$Suite"
    Click-Id 'CloseButton'
    $null = Wait-For { !(Find-Id 'AutomationX') } 'cancel automation edit'
    Set-Switch 'ScriptMode' $true
    if ((Read-IdValue 'ScriptSource') -cne $source) { throw 'Automation source changed on reopen' }
    $record.checks['automation'] = @{ suite=$Suite; forms=$ops; sha256=$row.source_sha256; id=$row.id; revision=$row.revision }
    Click-Id 'BackScripts'
    Observe 'automation' "$Suite ($($ops.Count) forms), syntax, focus, save/reopen, cancel"
}

function Test-Sampling {
    Navigate-To 'NavScripts'
    Click-Id 'NewScript'
    Set-IdValue 'ScriptName' 'Sampling089To092'
    Set-Switch 'ScriptMode' $false
    foreach ($pair in @(@('等待颜色变化','colorWait'), @('检测画面变化','changed'),
                        @('等待画面稳定','stable'), @('进度条识别','bar'))) {
        $title, $name = $pair
        Click-Id "AddStep_$title"
        Set-IdValue 'SampleResult' $name
        if ($name -ne 'bar') {
            Set-IdValue 'SampleTimeout' $(if ($name -eq 'changed') { '0.3' } else { '3' })
            Set-IdValue 'SampleInterval' '0.1'
        }
        if ($name -eq 'colorWait') {
            Click-Id 'SamplePoint'
            Set-IdValue 'SampleX' '120'
            Set-IdValue 'SampleY' '85'
        } else {
            Click-Id 'FlowRegionEnable'
            Set-IdValue 'FlowRegionX' '100'
            Set-IdValue 'FlowRegionY' '80'
            Set-IdValue 'FlowRegionW' '40'
            Set-IdValue 'FlowRegionH' '10'
        }
        if ($name -eq 'stable') { Set-IdValue 'SampleDuration' '0.2' }
        if ($name -eq 'bar') { Set-IdValue 'SampleColor' '#0D0B07' }
        Click-Id 'PrimaryButton'
        $null = Wait-For { !(Find-Id 'SampleResult') -and (Find-Id 'AssemblySteps').Current.IsEnabled } "added $name"
        $null = Wait-For { Test-OwnedFocus 'AssemblySteps' } "focus after $name"
    }
    Set-Switch 'ScriptMode' $true
    Assert-CurrentLuaSyntax 'sampling'
    $source = Read-IdValue 'ScriptSource'
    $row = Save-FlowRevision 1 'sampling.lua' $source 'Sampling089To092'
    Open-Script $row
    Set-Switch 'ScriptMode' $false
    $null = Find-AssemblyRow { (Item-Text $_) -match '进度条识别' } 'progress'
    Click-Id 'EditStep'
    if ((Read-IdValue 'SampleColor') -cne '#0D0B07') { throw 'Progress color was lost' }
    Set-IdValue 'SampleColor' '#FFFFFF'
    Screenshot 'sampling-cancel'
    Click-Id 'CloseButton'
    $null = Wait-For { !(Find-Id 'SampleResult') } 'cancel sampling edit'
    Set-Switch 'ScriptMode' $true
    if ((Read-IdValue 'ScriptSource') -cne $source) { throw 'Sampling source changed on reopen or cancel' }
    $record.checks['sampling'] = @{ sha256=$row.source_sha256; id=$row.id; revision=$row.revision }
    Click-Id 'BackScripts'
    Observe 'sampling' 'Four forms, focus, syntax, save/reopen, cancel'
}

function Test-SharedVariables {
    Navigate-To 'NavScripts'
    Click-Id 'NewScript'
    Set-IdValue 'ScriptName' 'Shared115'
    Set-Switch 'ScriptMode' $false
    $record['revision_choices'] = @()
    function Add-SharedRow($range, $operation, $key, $name, $kind='', $value='', $revision='') {
        Click-Id 'AddStep_共享与持久变量'
        Select-Combo (Control 'DataScope') $range
        Select-Combo (Control 'DataOperation') $operation
        Set-IdValue 'DataKey' $key
        if ($kind) {
            Select-Combo (Control 'DataInputType') $kind
            Set-IdValue 'DataInput' $value
        }
        if ($revision) {
            $probe = [ordered]@{ operation=$operation; key=$key; expected=$revision; candidates=@(); actual=$null }
            $record.revision_choices += $probe
            $button = Wait-For {
                if ((Read-IdValue 'DataKey') -cne $key) { return }
                $buttons = $script:root.FindAll($scope, [Windows.Automation.PropertyCondition]::new(
                    $ae::ControlTypeProperty, [Windows.Automation.ControlType]::Button))
                $probe.candidates = @($buttons | Where-Object { $_.Current.AutomationId -like 'DataRevision_*' } |
                    ForEach-Object { $_.Current.Name })
                $buttons | Where-Object {
                    $_.Current.AutomationId -ceq "DataRevision_$revision" -and $_.Current.Name -ceq $revision -and
                    $_.Current.IsEnabled
                } | Select-Object -First 1
            } "receipt button $revision"
            if ($probe.candidates -ccontains 'ownCount.revision') { throw 'Execution receipt leaked into session choices' }
            if ($operation -eq '删除变量' -and $probe.candidates -cnotcontains 'before.revision') {
                throw 'Read receipt missing when selecting the write revision'
            }
            Click-El $button
            $null = Wait-For {
                $probe.actual = Read-IdValue 'DataRight'
                $probe.actual -ceq $revision
            } "selected $revision"
            Screenshot "shared-revision-$name"
            if ((Control 'DataScopeNote').Current.Name -notmatch '冲突') { throw 'Conflict guidance missing' }
        }
        Set-IdValue 'DataName' $name
        $null = Wait-For { (Read-IdValue 'DataName') -ceq $name } "result name $name"
        Click-Id 'PrimaryButton'
        $null = Wait-For { !(Find-Id 'DataName') -and (Find-Id 'AssemblySteps').Current.IsEnabled } "added $name"
        $null = Wait-For { Test-OwnedFocus 'AssemblySteps' } "focus after $name"
        Observe 'shared-row' "$operation $name"
    }
    Add-SharedRow '局部' '写入变量' 'initial' 'initial' '数值' '7'
    Add-SharedRow '执行' '原子累加' '订单' 'ownCount' '数值' '1'
    Add-SharedRow '会话共享' '读取变量' '订单' 'before'
    Add-SharedRow '会话共享' '写入变量' '订单' 'savedState' '引用字段' 'initial' 'before.revision'
    Add-SharedRow '会话共享' '删除变量' '订单' 'removedState' '' '' 'savedState.revision'
    Set-Switch 'ScriptMode' $true
    Assert-CurrentLuaSyntax 'shared'
    $source = Read-IdValue 'ScriptSource'
    if (!$source.Contains("variable_v2('session'") -or !$source.Contains("variable_v2('execution'") -or
        !$source.Contains("local initial =") -or !$source.Contains("'delete'")) { throw 'Scope generation mismatch' }
    $row = Save-FlowRevision 1 'shared.lua' $source 'Shared115'
    Open-Script $row
    Set-Switch 'ScriptMode' $false
    $null = Find-AssemblyRow { (Item-Text $_) -match 'removedState' } 'shared delete'
    Click-Id 'EditStep'
    if ((Read-IdValue 'DataRight') -cne 'savedState.revision' -or (Read-IdValue 'DataKey') -cne '订单') {
        throw 'Shared delete lost its key or revision'
    }
    Click-Id 'CloseButton'
    $null = Wait-For { !(Find-Id 'DataName') -and (Test-OwnedFocus 'AssemblySteps') } 'cancel shared delete'
    $null = Find-AssemblyRow { (Item-Text $_) -match '写入变量.*savedState' } 'shared write'
    Click-Id 'EditStep'
    if ((Read-IdValue 'DataRight') -cne 'before.revision' -or (Read-IdValue 'DataKey') -cne '订单') {
        throw 'Shared write lost its key or revision'
    }
    Screenshot 'shared-write'
    Set-IdValue 'DataKey' 'discard'
    Click-Id 'CloseButton'
    $null = Wait-For { !(Find-Id 'DataName') -and (Test-OwnedFocus 'AssemblySteps') } 'cancel shared edit'
    Set-Switch 'ScriptMode' $true
    if ((Read-IdValue 'ScriptSource') -cne $source) { throw 'Shared source changed on reopen or cancel' }
    $record.checks['shared'] = @{ sha256=$row.source_sha256; id=$row.id; revision=$row.revision }
    Click-Id 'BackScripts'
    Observe 'shared' 'Three scopes, revision picker, conflict guidance, focus, save/reopen, cancel'
}

function Test-Variables {
    Navigate-To 'NavScripts'
    Click-Id 'NewScript'
    Set-IdValue 'ScriptName' 'Variables084To088'
    Set-Switch 'ScriptMode' $false

    function Add-DataRow($group, $action, $name, $fields) {
        Click-Id "AddStep_$group"
        if ($action) { Select-Combo (Control 'DataOperation') $action }
        foreach ($id in $fields.Keys) {
            if ($id -in 'DataInputType','DataLeftUnit','DataScope') {
                Select-Combo (Control $id) $fields[$id]
            } else { Set-IdValue $id $fields[$id] }
        }
        if ($name -eq 'orderNo') {
            $record['previews'] = @()
            foreach ($probe in @(@('(', '正则表达式无效'), @('()', '空串'), @('([A-Z]+-\d+)', 'AB-123'))) {
                $pattern, $expected = $probe
                Set-IdValue 'DataRight' $pattern
                $sample = [ordered]@{ pattern=$pattern; expected=$expected; actual=$null; matched=$false }
                $record.previews += $sample
                Click-Id 'DataPreview'
                $null = Wait-For {
                    $result = Find-Id 'DataPreviewResult'
                    $sample.actual = if ($result) { $result.Current.Name } else { $null }
                    $sample.ready = (Find-Id 'DataPreview').Current.IsEnabled
                    $sample.input = Read-IdValue 'DataRight'
                    $sample.matched = $sample.ready -and $sample.input -ceq $pattern -and
                        $null -ne $sample.actual -and $sample.actual.Contains($expected)
                    $sample.matched
                } "regex preview $expected"
                Observe 'preview' $sample.actual
                if ($pattern -eq '(') { Screenshot 'regex-invalid' }
                if ($pattern -eq '()') {
                    Set-IdValue 'DataRight' 'changed'
                    $null = Wait-For {
                        $previous = Find-Id 'DataPreviewResult'
                        !$previous -or !$previous.Current.Name
                    } 'previous preview cleared on input change'
                    $record['preview_cleared'] = $true
                }
            }
        }
        Set-IdValue 'DataName' $name
        Click-Id 'PrimaryButton'
        $null = Wait-For { !(Find-Id 'DataName') -and (Find-Id 'AssemblySteps').Current.IsEnabled } "added $name"
        $null = Wait-For { Test-OwnedFocus 'AssemblySteps' } "keyboard focus after $name"
    }

    Add-DataRow '数学与坐标运算' '' 'pixel' ([ordered]@{ DataLeftUnit='screen_physical'; DataInput='-120'; DataRight='5' })
    Add-DataRow '文本处理' '分割' 'parts' ([ordered]@{ DataInputType='文本'; DataInput='甲..乙'; DataRight='.' })
    Add-DataRow 'OCR 正则提取' '' 'orderNo' ([ordered]@{ DataInputType='文本'; DataInput='订单 AB-123，金额 45.60'; DataRight='([A-Z]+-\d+)'; DataField='1' })
    Add-DataRow '运行与失败计数' '增加' 'runCount' ([ordered]@{ DataScope='整次执行'; DataCounter='runs'; DataInput='1' })
    Add-DataRow '列表与数组' '长度' 'size' ([ordered]@{ DataInput='parts' })
    Click-Id 'AddStep_遍历列表与识别明细'
    Set-IdValue 'FlowForVar' 'parts'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowForVar') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'traversal'
    Set-Switch 'ScriptMode' $true
    Assert-CurrentLuaSyntax 'variables'
    $source = Read-IdValue 'ScriptSource'
    $row = Save-FlowRevision 1 'variables.lua' $source 'Variables084To088'
    Open-Script $row
    Set-Switch 'ScriptMode' $false
    $null = Find-AssemblyRow { (Item-Text $_) -match 'orderNo' } 'regex variable'
    Click-Id 'EditStep'
    if ((Read-IdValue 'DataRight') -cne '([A-Z]+-\d+)') { throw 'Lost regex pattern' }
    Set-IdValue 'DataRight' 'discard'
    Screenshot 'variables-cancel'
    Click-Id 'CloseButton'
    $null = Wait-For { !(Find-Id 'DataName') } 'cancel variable edit'
    Set-Switch 'ScriptMode' $true
    if ((Read-IdValue 'ScriptSource') -cne $source) { throw 'Variable source changed on reopen or cancel' }
    $record.checks['variables'] = @{ sha256=$row.source_sha256; id=$row.id; revision=$row.revision }
    Click-Id 'BackScripts'
    Observe 'variables' 'Five forms, list traversal, keyboard focus, syntax, save/reopen, cancel'
}

function Test-FlowUi {
    Navigate-To 'NavScripts'
    Click-Id 'NewScript'
    $null = Wait-For { Find-Id 'ScriptName' } 'new script editor opened'
    Set-IdValue 'ScriptName' 'Phase2Flow16Cards'
    Set-Switch 'ScriptMode' $false

    # 068 Variable assignment (explicit text op)
    Click-Id 'AddStep_设置变量'
    Select-Combo (Named-Combo '操作') '文本'
    Set-IdValue 'VariableDisplay' 'flowMode'
    Set-IdValue 'VariableName' 'flowMode'
    Set-IdValue 'VariableInput' 'done'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'VariableName') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'variable added'

    function Set-FlowRegion {
        Click-Id 'FlowRegionEnable'
        Set-IdValue 'FlowRegionX' '-250'
        Set-IdValue 'FlowRegionY' '-100'
        Set-IdValue 'FlowRegionW' '400'
        Set-IdValue 'FlowRegionH' '200'
    }

    # 079 OCR FindText
    Click-Id 'AddStep_OCR 文字定位'
    Set-IdValue 'FlowOcrText' '加载中'
    Set-IdValue 'FlowOcrMinConf' '0.5'
    Set-FlowRegion
    Set-IdValue 'FlowOcrResultVar' 'ocrHit'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowOcrText') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'find_text added'

    # 069 If / ElseIf / Else + 074 StopScript inside If branch
    Click-Id 'AddStep_条件分支 (如果)'
    Select-Combo (Control 'FlowClauseOp') '大于等于'
    Set-IdValue 'FlowClauseLeft' 'ocrHit.matches[1].confidence'
    Set-IdValue 'FlowClauseRight' '0.9'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowClauseLeft') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'if added'
    Click-Id 'AddStep_结束执行'
    Set-IdValue 'FlowStopReason' 'branch_stop'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowStopReason') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'stop added'
    Click-Id 'AddStep_否则如果'
    Set-IdValue 'FlowClauseLeft' 'ocrHit.found'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowClauseLeft') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'elseif added'
    Click-Id 'AddStep_返回结果'
    Select-Combo (Named-Combo '返回形式') '文本常量'
    Set-IdValue 'FlowReturnValue' 'low'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowReturnValue') } 'low return added'
    Click-Id 'AddStep_否则'
    Select-TopEnd

    # 070 For + 073 Continue + 072 Break
    Click-Id 'AddStep_定次循环 (For)'
    Set-IdValue 'FlowForCount' '3'
    Set-IdValue 'FlowForIndex' 'idx'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowForCount') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'for added'
    Click-Id 'AddStep_条件分支 (如果)'
    Select-Combo (Control 'FlowClauseOp') '等于'
    Set-IdValue 'FlowClauseLeft' 'idx'
    Set-IdValue 'FlowClauseRight' '1'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowClauseLeft') } 'loop condition'
    Click-Id 'AddStep_跳过本次循环'
    Click-Id 'AddStep_否则'
    Click-Id 'AddStep_跳出循环 (Break)'
    Select-TopEnd

    # 071 While, Repeat, WaitUntil
    Click-Id 'AddStep_条件循环 (While)'
    Set-IdValue 'FlowClauseLeft' 'ocrHit.found'
    Set-IdValue 'FlowLoopInterval' '50'
    Set-IdValue 'FlowLoopTimeout' '500'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowLoopTimeout') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'while added'
    Select-TopEnd

    Click-Id 'AddStep_后测循环 (Repeat)'
    Set-IdValue 'FlowClauseLeft' 'ocrHit.found'
    Set-IdValue 'FlowLoopInterval' '50'
    Set-IdValue 'FlowLoopTimeout' '500'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowLoopTimeout') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'repeat added'
    Select-TopEnd

    Click-Id 'AddStep_等待满足再向下'
    Set-IdValue 'FlowClauseLeft' 'ocrHit.found'
    Set-IdValue 'FlowLoopInterval' '50'
    Set-IdValue 'FlowLoopTimeout' '500'
    Set-IdValue 'FlowWaitResultVar' 'waitCondRes'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowWaitResultVar') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'wait_until added'
    Select-TopEnd

    # 075 Label + Goto
    Click-Id 'AddStep_标签'
    Set-IdValue 'FlowLabelName' 'retry_lbl'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowLabelName') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'label added'
    Click-Id 'AddStep_跳转'
    $null = Wait-For { Find-Id 'FlowGotoTarget' } 'goto dialog'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowGotoTarget') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'goto added'

    Click-Name '上移'
    Select-TopEnd

    # 076 CallScript (targets seeded FlowChild076)
    Click-Id 'AddStep_调用子脚本'
    Select-Combo (Control 'FlowCallScriptTarget') 'FlowChild076'
    Set-IdValue 'FlowCallArg_label' 'btn_ok'
    Set-IdValue 'FlowCallResultVar' 'childRes'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowCallResultVar') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'call_script added'

    # 077 Switch + Case + Default
    Click-Id 'AddStep_多分支 Switch'
    Set-IdValue 'FlowSwitchVar' 'flowMode'
    Set-IdValue 'FlowSwitchCaseInit' 'done'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowSwitchVar') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'switch added'
    Click-Id 'AddStep_增加 Case'
    Set-IdValue 'FlowCaseValue' 'missed'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowCaseValue') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'switch case added'
    Click-Id 'AddStep_增加 Case'
    Set-IdValue 'FlowCaseValue' 'third'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowCaseValue') } 'third case'
    $null = Find-AssemblyRow { (Item-Text $_) -match '默认分支 Default' } 'single default'
    Select-TopEnd

    # 078 Hotkey, 080 ClickText, 081 WaitTarget, 082 WaitText, 083 VisualAssert, 074 ReturnValue
    Click-Id 'AddStep_组合快捷键'
    Click-Id 'FlowHotkeyRemove2'
    $null = Wait-For { !(Find-Id 'FlowHotkeyKey2') -and !(Control 'FlowHotkeyRemove1').Current.IsEnabled } 'one key minimum'
    Click-Id 'FlowHotkeyAddKey'
    Select-Combo (Control 'FlowHotkeyKey2') 'c'
    foreach ($slot in 3..5) {
        Click-Id 'FlowHotkeyAddKey'
        $null = Wait-For { Find-Id "FlowHotkeyKey$slot" } "added key $slot"
    }
    $null = Wait-For { !(Control 'FlowHotkeyAddKey').Current.IsEnabled } 'five key limit'
    foreach ($slot in 5..4) {
        Click-Id "FlowHotkeyRemove$slot"
        $null = Wait-For { !(Find-Id "FlowHotkeyKey$slot") } "removed key $slot"
    }
    Select-Combo (Control 'FlowHotkeyKey2') 'a'
    Click-Id 'PrimaryButton'
    $null = Wait-For { (Find-Id 'FlowValidationError').Current.Name -match '重复' -and (Find-Id 'FlowHotkeyKey3') } 'duplicate rejected in place'
    Select-Combo (Control 'FlowHotkeyKey2') 'c'
    $null = Wait-For { (Find-Id 'FlowHotkeyOrder').Current.Name -match 'ctrl → c → a.*a → c → ctrl' } 'hotkey order'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowHotkeyAddKey') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'hotkey added'

    Click-Id 'AddStep_OCR 文字点击'
    Set-IdValue 'FlowClickText' '确定'
    Set-FlowRegion
    Set-IdValue 'FlowClickTextVar' 'bad-name'
    Click-Id 'PrimaryButton'
    $null = Wait-For { (Find-Id 'FlowValidationError').Current.Name -match '标识符' -and (Read-IdValue 'FlowClickTextVar') -eq 'bad-name' } 'invalid result binding preserved for repair'
    Set-IdValue 'FlowClickTextVar' 'clickRes'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowClickText') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'click_text added'

    Click-Id 'AddStep_等待目标出现或消失'
    Select-Combo (Named-Combo '到期后路径') '继续向下（不强制停止）'
    Set-IdValue 'FlowWaitTargetVar' 'waitTgtRes'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowWaitTargetVar') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'wait_target added'

    Click-Id 'AddStep_等待文字出现或消失'
    Set-IdValue 'FlowWaitTextQuery' '完成'
    Set-FlowRegion
    Set-IdValue 'FlowWaitTextVar' 'waitTxtRes'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowWaitTextQuery') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'wait_text added'

    Click-Id 'AddStep_视觉断言'
    Set-IdValue 'FlowClauseLeft' 'clickRes.found'
    Set-IdValue 'FlowAssertMessage' '确定文字未命中'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowAssertMessage') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'visual_assert added'

    Click-Id 'AddStep_返回结果'
    Select-Combo (Named-Combo '返回形式') '引用变量/字段'
    Set-IdValue 'FlowReturnValue' 'childRes'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowReturnValue') -and (Find-Id 'AssemblySteps').Current.IsEnabled } 'return added'

    # Step 1 -> Switch to Lua and assert all 16 cards generated
    Set-Switch 'ScriptMode' $true
    $lua1 = Read-IdValue 'ScriptSource'
    foreach ($needle in @('find_text_v2(', 'elseif ', 'else', 'stop_script(', 'for idx = 1, 3', '__st_cont_', 'break', 'while ', 'repeat', '::retry_lbl::', 'goto retry_lbl', 'call_script(', 'local __st_sw_', 'hotkey(', 'click_text_v2(', 'wait_for_target_v2(', 'wait_for_text_v2(', 'assert(', 'return', 'ScreenTrigger.flow:')) {
        if ($lua1 -notmatch [regex]::Escape($needle)) {
            throw "Generated 16-card Phase 2 Lua missing expected construct: $needle"
        }
    }

    $first = Save-FlowRevision 1 'generated.lua' $lua1
    Open-Script $first
    Set-Switch 'ScriptMode' $true
    $lua1 = [IO.File]::ReadAllText((Join-Path $folder.FullName 'generated.lua'))

    # Step 2 -> Manual unrelated Lua edit, switch BACK to Assembly, verify manual step + edit target step
    $manualPrefix = "-- manual-keep-line`nlocal manualMarker = 'stay'; wait(0.01)`n"
    $manualPrefix += 'if false then' + [char]10 + '  click_anchor({version=1,scope="window",strategy="relative",reference_width=520,reference_height=260,x=260,y=130},"left",1,20); -- old recording' + [char]10 + '  action_with_policy({version=1,delay_ms={10,40},offset=false},"click_anchor",{version=1,scope="window",strategy="relative",reference_width=520,reference_height=260,x=260,y=130},"left",1,0)' + [char]10 + 'end' + [char]10 + ''
    $luaManual = $manualPrefix + $lua1
    [IO.File]::WriteAllText((Join-Path $folder.FullName 'manual.lua'), $luaManual, [Text.UTF8Encoding]::new($false))
    Assert-CurrentLuaSyntax 'before-manual'
    Set-IdValue 'ScriptSource' $luaManual
    $null = Wait-For {
        if (!(Read-IdValue 'ScriptSource').StartsWith('-- manual-keep-line')) { return }
        $feedback = Find-Id 'ScriptSyntaxResult'
        !$feedback -or $feedback.Current.Name -cne '语法检查通过'
    } 'previous syntax feedback cleared after manual edit'
    $record['syntax_cleared_after_edit'] = $true
    $null = Wait-For { (Read-IdValue 'ScriptSource') -match 'manualMarker' } 'manual Lua edit reflected in source box'

    Set-Switch 'ScriptMode' $false
    $null = Find-AssemblyRow { (Item-Text $_) -match 'manualMarker|wait\(0\.01\)' } 'manual Lua step in Assembly'
    Edit-FlowField 'OCR 文字定位.*加载中' 'FlowOcrText' '确认修改'
    Edit-FlowField '如果.*confidence' 'FlowClauseRight' '0.88'
    Edit-FlowField '主动结束脚本.*branch_stop' 'FlowStopReason' 'high'
    Edit-FlowField '定次循环' 'FlowForCount' '4'
    Edit-FlowField '等待满足再向下' 'FlowLoopInterval' '40'
    Edit-FlowField '标签 ::retry_lbl::' 'FlowLabelName' 'forward_lbl'
    Edit-FlowField '调用子脚本.*FlowChild076' 'FlowCallArg_label' 'btn_edited'
    Edit-FlowField '分支 Case.*third' 'FlowCaseValue' 'edited'
    Edit-FlowField 'OCR 文字点击.*确定' 'FlowClickText' '确认点击'
    Edit-FlowField '等待目标出现' 'FlowWaitTargetVar' 'targetEdited'
    Edit-FlowField '等待文字出现.*完成' 'FlowWaitTextQuery' '完成修改'
    Edit-FlowField '视觉断言' 'FlowAssertMessage' 'edited_assert'
    $null = Find-AssemblyRow { (Item-Text $_) -match '组合快捷键' } 'edit hotkey'
    Click-Id 'EditStep'
    Select-Combo (Control 'FlowHotkeyKey2') 'b'
    Click-Id 'PrimaryButton'
    $null = Wait-For { !(Find-Id 'FlowHotkeyKey2') } 'edited hotkey'
    $null = Find-AssemblyRow { (Item-Text $_) -match '定次循环' } 'cancel invalid form'
    Click-Id 'EditStep'
    Set-IdValue 'FlowForCount' '-1'
    Click-Id 'PrimaryButton'
    $null = Wait-For { (Find-Id 'FlowValidationError').Current.Name -match '非负整数' -and (Read-IdValue 'FlowForCount') -eq '-1' -and (Find-Id 'CloseButton').Current.IsEnabled } 'invalid count rejected'
    Click-Id 'CloseButton'
    $null = Wait-For { !(Find-Id 'FlowForCount') } 'cancelled invalid edit'

    # Collapse, expand, duplicate on For loop inside Assembly
    $null = Find-AssemblyRow { (Item-Text $_) -match '定次循环' } 'For header row'
    $record['assembly_navigation'] = [ordered]@{}
    Click-Id 'AssemblyCollapse'
    $original = Wait-AssemblyFocus 'collapse'
    Click-Id 'AssemblyCollapse'
    $null = Wait-AssemblyFocus 'expand' $original
    Click-Id 'AssemblyDuplicate'
    $null = Wait-AssemblyFocus 'duplicate' $original
    if (!(Test-OwnedFocus 'AssemblySteps')) { throw 'Lost AssemblySteps focus before Home' }
    [Windows.Forms.SendKeys]::SendWait('{HOME}')
    $null = Wait-AssemblyFocus 'home'

    # Step 3 -> Switch back to Lua, verify manual bytes preserved + Assembly edit applied, syntax check, Save & Reopen
    Set-Switch 'ScriptMode' $true
    $luaFinal = Read-IdValue 'ScriptSource'
    $normFinal = ($luaFinal -replace '\r\n?', "`n")
    if (-not $normFinal.StartsWith("-- manual-keep-line`nlocal manualMarker = 'stay'; wait(0.01)`n")) {
        throw 'Manual unrelated Lua header drifted after Assembly roundtrip edit'
    }
    if ($normFinal -notmatch '确认修改' -or [regex]::Matches($normFinal, '::__st_cont_').Count -lt 2) {
        throw 'Assembly re-edit or For duplicate missing after returning to Lua'
    }
    Assert-CurrentLuaSyntax 'flow-ui'

    $savedRow = Save-FlowRevision 2 'saved.lua' $normFinal
    if ($savedRow.id -ne $first.id) { throw 'Script identity changed' }
    $record.checks['flow-ui-16-cards'] = [ordered]@{
        script_id = $savedRow.id
        revision = $savedRow.revision
        sha256 = $savedRow.source_sha256
        lua_length = $normFinal.Length
        cards_covered = @('068-var','069-if-elseif-else','070-for','071-while-repeat-waituntil','072-break','073-continue','074-stop-return','075-label-goto','076-call-script','077-switch-case-default','078-hotkey','079-find-text','080-click-text','081-wait-target','082-wait-text','083-visual-assert')
    }

    Open-Script $savedRow
    Set-Switch 'ScriptMode' $true
    if (((Read-IdValue 'ScriptSource') -replace '\r\n?', "`n") -cne $normFinal) {
        throw 'Reopened 16-card Flow Lua source drifted after save/reopen'
    }
    Set-Switch 'ScriptMode' $false
    $null = Find-AssemblyRow { (Item-Text $_) -match 'manualMarker|wait\(0\.01\)' } 'manual step survived reopen'
    $null = Find-AssemblyRow { (Item-Text $_) -match '确认修改' } 'edited FindText survived reopen'
    Click-Id 'BackScripts'
    Observe 'flow-ui' 'Verified 16-card Phase 2 Assembly -> Lua manual edit -> Assembly re-edit -> Save & Reopen roundtrip'
}

function Open-Target($label) {
    Click-Name $label
    $null = Wait-For { (Read-IdValue 'TargetName') -eq ($label -split '　')[-1] } $label
}

function Set-TargetEditorScroll([double]$percent) {
    $viewer = Control 'TargetEditorScroll'
    $scroll = $viewer.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
    if ($scroll.Current.VerticallyScrollable) {
        $scroll.SetScrollPercent([Windows.Automation.ScrollPattern]::NoScroll, $percent)
        $null = Wait-For {
            !$scroll.Current.VerticallyScrollable -or [Math]::Abs($scroll.Current.VerticalScrollPercent - $percent) -lt 1
        } "target form at $percent percent"
    }
}

function Test-OwnedFocus($id) {
    if ([UiRemProbe]::GetForegroundWindow() -ne [IntPtr]$script:root.Current.NativeWindowHandle) { return $false }
    $node = $ae::FocusedElement
    while ($node -and $node.Current.ProcessId -eq $script:app.Id) {
        if ($node.Current.AutomationId -eq $id) { return $true }
        $node = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($node)
    }
    return $false
}

function Set-TemplateNumber($id, [string]$text) {
    # The NumberBox peer is a spinner. Only its inner text editor takes focus.
    $box = Wait-For {
        $el = Find-Id $id
        if ($el -and $el.Current.IsEnabled -and !$el.Current.IsOffscreen) { $el }
    } "$id visible in target form"
    $edit = if ($box.Current.ControlType -eq [Windows.Automation.ControlType]::Edit) {
        $box
    } else {
        $box.FindFirst($scope, [Windows.Automation.PropertyCondition]::new(
            $ae::ControlTypeProperty, [Windows.Automation.ControlType]::Edit))
    }
    if ($edit -and $edit.Current.IsKeyboardFocusable -and !$edit.Current.IsOffscreen) {
        try { $edit.SetFocus() }
        catch [System.InvalidOperationException] { Observe $id 'Text peer rejected focus, using form tab order' }
    }
    if (!(Test-OwnedFocus $id)) {
        # Some WinUI peers hide the TextBox. Traverse the real form tab order,
        # stopping at the requested field, never typing into a different one.
        (Control 'ConditionLeafId').SetFocus()
        $null = Wait-For { Test-OwnedFocus 'ConditionLeafId' } 'condition ID focused'
        for ($i = 0; $i -lt 8 -and !(Test-OwnedFocus $id); $i++) {
            if ([UiRemProbe]::GetForegroundWindow() -ne [IntPtr]$script:root.Current.NativeWindowHandle -or
                $ae::FocusedElement.Current.ProcessId -ne $script:app.Id) { throw "Lost focus before $id" }
            $previous = $ae::FocusedElement
            [Windows.Forms.SendKeys]::SendWait('{TAB}')
            $null = Wait-For { ![Windows.Automation.Automation]::Compare($ae::FocusedElement, $previous) } 'field focus changed'
        }
    }
    $null = Wait-For { Test-OwnedFocus $id } "$id keyboard focus"
    # Submit through the decimal text parser. RangeValue.SetValue loses precision.
    if ($text -notmatch '^-?[0-9]+([.][0-9]+)?$') { throw 'Expected a decimal number' }
    [Windows.Forms.SendKeys]::SendWait("^a$text{ENTER}")
    $range = $null
    if ($box.TryGetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern, [ref]$range)) {
        Observe $id "typed=$text, UIA=$($range.Current.Value)"
    }
}

function Wait-CleanTargetTransition($nextId) {
    $null = Wait-For {
        if (Find-Name '保存目标的修改？') {
            throw "Unexpected target prompt before $nextId on an unchanged draft"
        }
        $next = Find-Id $nextId
        if ($next -and $next.Current.IsEnabled) {
            $nextId -ne 'TargetName' -or $next.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -eq ''
        }
    } "unchanged target -> $nextId"
}

function Test-Conditions {
    Navigate-To 'NavGroups'
    Open-Target '#1　T056-MultiLeaf'
    foreach ($phase in 'threshold','scale','discard') {
        Select-Row 'ConditionNodesList' 'leaf_tpl\b'
        $null = Wait-For { (Read-IdValue 'ConditionLeafId') -eq 'leaf_tpl' } 'template leaf selected'
        Set-TargetEditorScroll 100
        switch ($phase) {
            'threshold' { Set-TemplateNumber 'TplThreshold' '0.81' }
            'scale' {
                Set-TemplateNumber 'TplScaleMin' '0.02'
                Set-TemplateNumber 'TplScaleMax' '0.9'
            }
            'discard' { Set-TemplateNumber 'TplScaleMin' '-0.2' }
        }
        if ($phase -eq 'threshold') {
            $null = Wait-For {
                List-Items 'ConditionNodesList' | Where-Object { (Item-Text $_) -match 'leaf_tpl\b.*模板\(0[.,]81' } |
                    Select-Object -First 1
            } 'template condition updated before saving'
        }
        if ($phase -eq 'discard') {
            $null = Wait-For {
                $script:root.FindAll($scope, [Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[Windows.Automation.ControlType]::Text)) |
                    Where-Object { $_.Current.Name -match '缩放区间.*0 到 1' } | Select-Object -First 1
            } 'inline error'
            Screenshot 'invalid-scale'
            Set-TargetEditorScroll 0
            Click-Id 'NewTarget'
            Invoke-WinUiDialogChoice '保存目标的修改？' 'SecondaryButton' '放弃修改'
            $null = Wait-For { (Read-IdValue 'TargetName') -eq '' } 'discarded'
        } else {
            Set-TargetEditorScroll 0
            Click-Id 'SaveTarget'
            $rev = if ($phase -eq 'threshold') { 2 } else { 3 }
            $null = Wait-For {
                ((Read-CatalogJson | ConvertFrom-Json).targets | Where-Object id -eq $seedSummary.t056.id).revision -eq $rev
            } "target revision $rev"
            Click-Id 'NewTarget'
            Wait-CleanTargetTransition 'TargetName'
            Open-Target '#1　T056-MultiLeaf'
        }
        if ($phase -eq 'threshold') { Assert-Catalog $phase @('conditions','2','0.81','0.05','1') }
        else { Assert-Catalog $phase @('conditions','3','0.81','0.02','0.9') }
    }
}

function Start-LongRun {
    Select-Combo (Control 'WorkScript') 'LongWork054'
    Click-Id 'StartWork'
    $null = Wait-For { (Control 'StartWork').Current.Name -eq '停止' } 'LongWork054 running'
}

function Read-History {
    Get-ChildItem -LiteralPath (Join-Path $dataDir 'history') -Filter '*.json' -ErrorAction SilentlyContinue |
        ForEach-Object { Get-Content -LiteralPath $_.FullName -Encoding UTF8 -Raw | ConvertFrom-Json }
}

function Wait-Roots([int]$count, [int]$total) {
    $null = Wait-For {
        $runs = @(Read-History)
        $active = @($runs | Where-Object { $_.status -in 'starting','running','paused' })
        $runs.Count -eq $total -and $active.Count -eq $count
    } "$count active, $total recorded"
    $record.checks["roots-$total-$count"] = @(Read-History)
}

function Open-Lab {
    Navigate-To 'NavRecognition'
    Pick-NativeFile 'LabImportImage' $seedSummary.large_img
    $null = Wait-For { (Control 'LabFrameInfo').Current.Name -match '1920\s*[×x]\s*1080' } 'large frame'
    Set-Switch 'LabModeSwitch' $false
    Select-Combo (Control 'LabTargetPicker') '#2　T054-SlowScale'
}

function Test-Stop {
    Start-LongRun
    Click-Id 'StartWorkParallel'
    Wait-Roots 2 2
    Click-Id 'StartWorkParallel'
    Wait-Roots 3 3
    Open-Lab
    Click-Id 'LabRunTarget'
    $null = Wait-For { (Find-Id 'LabCancelJob').Current.IsEnabled } 'in-flight job'
    $selected = (Control 'ActiveRunsSelector').GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name
    if ($selected -notmatch '\(([a-zA-Z0-9-]{8})\)') { throw "Cannot identify selected root: $selected" }
    $prefix = $Matches[1]
    if (!(Find-Id 'LabCancelJob').Current.IsEnabled) { throw 'Recognition completed before stop' }
    Click-Id 'BarStopButton'
    Wait-Roots 2 3
    $cancelled = @(Read-History | Where-Object status -eq 'cancelled')
    if ($cancelled.Count -ne 1 -or $cancelled[0].execution_id -notlike "$prefix*") { throw 'Wrong root stopped' }
    Click-Id 'BarPauseButton'
    $null = Wait-For { (Read-History | Where-Object status -eq 'paused') } 'remaining root pausable'
    Click-Id 'BarStopAllButton'
    Wait-Roots 0 3
    if (@(Read-History | Where-Object status -eq 'cancelled').Count -ne 3) { throw 'Incorrect stop results' }
    Observe 'stop' "Stopped $selected, then remaining two roots"
}

function Test-Navigation {
    Start-LongRun
    Navigate-To 'NavRecognition'
    Pick-NativeFile 'LabImportImage' $seedSummary.ocr_img
    $null = Wait-For { (Control 'LabFrameInfo').Current.Name -match '640\s*[×x]\s*360' } 'OCR frame'
    Set-Switch 'LabModeSwitch' $true
    Click-Id 'LabRunOcr'
    $null = Wait-For { (Control 'LabResultSummary').Current.Name -match 'OCR 完成 · 共 [1-9]' } 'OCR result' 90
    Screenshot 'ocr'
    $original = Read-CatalogJson
    Click-Name '生成 OCR 条件'
    $null = Wait-For { @(List-Items 'ConditionNodesList' | Where-Object { (Item-Text $_) -match '文字「' }).Count -eq 1 } 'exactly one OCR condition'
    Screenshot 'draft'
    Set-IdValue 'TargetName' 'unsaved OCR draft'
    Navigate-To 'NavRecognition'
    Invoke-WinUiDialogChoice '保存目标的修改？' 'CloseButton' '继续编辑' 'TargetName'
    $null = Wait-For { (Find-Id 'TargetName').Current.IsEnabled -and (Read-IdValue 'TargetName') -eq 'unsaved OCR draft' } 'draft retained'
    Observe 'draft-focus' ($ae::FocusedElement.Current.AutomationId)
    Navigate-To 'NavRecognition'
    Invoke-WinUiDialogChoice '保存目标的修改？' 'SecondaryButton' '放弃修改'
    Wait-CleanTargetTransition 'LabImportImage'
    if ((Read-CatalogJson) -cne $original) { throw 'OCR draft persisted before save' }

    Navigate-To 'NavGroups'
    Open-Target '#2　T054-SlowScale'
    Navigate-To 'NavRecognition'
    Wait-CleanTargetTransition 'LabImportImage'
    if ((Read-CatalogJson) -cne $original) { throw 'Opening and leaving a saved target changed the catalog' }
    Set-Switch 'LabModeSwitch' $true
    Select-Combo (Control 'LabAtomicTool') '颜色检测 (detect_color)'
    Click-Name '生成颜色条件'
    $null = Wait-For { @(List-Items 'ConditionNodesList' | Where-Object { (Item-Text $_) -match 'RGB 颜色' }).Count -eq 1 } 'one color condition'
    if ((Read-CatalogJson) -cne $original) { throw 'Color draft persisted before save' }
    Screenshot 'color-draft'
    Navigate-To 'NavLogs'
    Invoke-WinUiDialogChoice '保存目标的修改？' 'PrimaryButton' '保存'
    $null = Wait-For { (Find-Id 'RefreshLogs').Current.IsEnabled } 'log page after target save'
    Assert-Catalog 'saved-color' @('backfill')
    Click-Id 'BarStopButton'
    Wait-Roots 0 1
    Click-Id 'RefreshLogs'
    Click-Id 'OpenHistoryScript'
    $null = Wait-For { (Read-IdValue 'ScriptName') -eq 'LongWork054' } 'log jump'
    Screenshot 'history-jump'
    Navigate-To 'NavWork'
    $null = Control 'StartWork'
    Observe 'navigation' 'Returned to work page'
}

function Test-Cancel {
    Start-LongRun
    Open-Lab
    $tools = [ordered]@{
        'target' = 'LabRunTarget'
        '文字识别 (recognize_text)' = 'LabRunOcr'
        '模板匹配 (match_template)' = 'LabRunPatchMatch'
        '轮廓匹配 (match_contour)' = 'LabRunPatchMatch'
        '颜色检测 (detect_color)' = 'LabRunColor'
    }
    foreach ($tool in $tools.Keys) {
        if ($tool -ne 'target') {
            Set-Switch 'LabModeSwitch' $true
            Select-Combo (Control 'LabAtomicTool') $tool
            if ($tool -match 'match_template|match_contour') {
                Pick-NativeFile '导入模板样本' $seedSummary.patch
                $null = Wait-For { Find-Name '裁剪导入图像' } 'crop dialog'
                Click-Id 'CloseButton'  # keep the imported patch at its original size
                $null = Wait-For { (Find-Id 'PatchLabel').Current.Name -match '150\s*×\s*100' } 'patch imported'
            }
        }
        $old = (Control 'LabResultSummary').Current.Name
        Click-Id $tools[$tool]
        $null = Wait-For { (Find-Id 'LabCancelJob').Current.IsEnabled -or (Find-Id 'LabResultSummary').Current.Name -ne $old } 'new job'
        $cancel = Control 'LabCancelJob'
        $requested = $cancel.Current.IsEnabled
        if ($requested) {
            try { Click-El $cancel } catch [Windows.Automation.ElementNotEnabledException] { $requested = $false }
        }
        $summary = Wait-For {
            if ((Find-Id $tools[$tool]).Current.IsEnabled -and !(Find-Id 'LabCancelJob').Current.IsEnabled) {
                $s = (Control 'LabResultSummary').Current.Name
                if ($s -match '^(已取消识别|OCR 完成|本次未命中|命中 )') { return $s }
                if ($s -and $s -notmatch '^正在') { throw "Unexpected terminal result ($tool): $s" }
            }
        } "terminal status $tool" 90
        if ($tool -eq 'target' -and (!$requested -or $summary -notmatch '^已取消识别')) { throw 'Target cancellation not observed' }
        Observe $tool "cancel requested=$requested, $summary"
        if ($summary -notmatch '^已取消') { $record.unobserved += "$tool 取消先到" }
        if (!(Find-Id 'BarStopButton').Current.IsEnabled) { throw 'Unrelated root stopped' }
    }
    Set-Switch 'LabModeSwitch' $false
    Click-Id 'LabRunTarget'
    $null = Wait-For { (Find-Id 'LabCancelJob').Current.IsEnabled } 'job before image switch'
    Pick-NativeFile 'LabImportImage' $seedSummary.ocr_img
    $null = Wait-For { (Control 'LabFrameInfo').Current.Name -match '640\s*[×x]\s*360' } 'frame changed'
    $null = Wait-For { (Find-Id 'LabRunTarget').Current.IsEnabled } 'prior job retired'
    if ((Control 'LabResultSummary').Current.Name -notmatch '等待识别') { throw 'Old job overwrote new scene' }
    Set-Switch 'LabModeSwitch' $true
    Select-Combo (Control 'LabAtomicTool') '文字识别 (recognize_text)'
    Click-Id 'LabRunOcr'
    $null = Wait-For { (Control 'LabResultSummary').Current.Name -match '^OCR 完成' } 'next recognition completed' 90
    Screenshot 'new-result'
    Navigate-To 'NavWork'
    Click-Id 'BarStopButton'
    Wait-Roots 0 1
}

function Test-Hotkeys {
    $hwnd = [IntPtr]$script:root.Current.NativeWindowHandle
    # Synthetic negative controls in this app only. Never send input with another window active.
    Navigate-To 'NavScripts'
    Open-Script $seedSummary.s055
    $box = Control 'ScriptName'
    $box.SetFocus()
    $null = Wait-For { $box.Current.HasKeyboardFocus -and [UiRemProbe]::GetForegroundWindow() -eq $hwnd } 'focused text input'
    try { [UiRemProbe]::keybd_event(75,0,0,[UIntPtr]::Zero) }
    finally { [UiRemProbe]::keybd_event(75,0,2,[UIntPtr]::Zero) }
    $null = Wait-For { (Read-IdValue 'ScriptName') -ne $seedSummary.s055.name } 'letter typed into text field'
    Set-Value $box $seedSummary.s055.name
    Click-Id 'BackScripts'
    $null = Control 'RecordScript'
    Navigate-To 'NavWork'
    (Control 'RefreshWindows').SetFocus()
    $null = Wait-For { [UiRemProbe]::GetForegroundWindow() -eq $hwnd } 'modifier control'
    try {
        [UiRemProbe]::keybd_event(16,0,0,[UIntPtr]::Zero)
        [UiRemProbe]::keybd_event(118,0,0,[UIntPtr]::Zero)
    } finally {
        [UiRemProbe]::keybd_event(118,0,2,[UIntPtr]::Zero)
        [UiRemProbe]::keybd_event(16,0,2,[UIntPtr]::Zero)
    }
    Start-Sleep -Milliseconds 600
    if ((Find-Id 'ActiveRunsBar') -or @(Read-History).Count) { throw 'Editor or modified key triggered a run' }
    Observe 'negative-controls' 'No root while typing or holding Shift'
    $total = 0
    foreach ($key in 75,118) {
        foreach ($round in 1,2) {
            (Control 'RefreshWindows').SetFocus()
            $null = Wait-For { [UiRemProbe]::GetForegroundWindow() -eq $hwnd } 'app in foreground'
            try {
                for ($i=0; $i -lt 6; $i++) {
                    if ([UiRemProbe]::GetForegroundWindow() -ne $hwnd) { throw 'Foreground changed' }
                    [UiRemProbe]::keybd_event($key,0,0,[UIntPtr]::Zero)
                    Start-Sleep -Milliseconds 100
                }
            } finally { [UiRemProbe]::keybd_event($key,0,2,[UIntPtr]::Zero) }
            $total++
            Wait-Roots 1 $total
            $run = Read-History | Where-Object status -eq 'running'
            $expected = if ($key -eq 75) { 'Hotkey-K' } else { 'Hotkey-F7' }
            if ($run.script_name -ne $expected) { throw 'Wrong hotkey target' }
            Observe $expected $run.execution_id
            Click-Id 'BarStopButton'
            Wait-Roots 0 $total
        }
    }
    if (@(Read-History).Count -ne 4) { throw 'Repeat generated duplicate starts' }
}

function Test-Picker {
    Navigate-To 'NavScripts'
    Click-Id 'RecordScript'
    Select-Combo (Named-Combo '录制环境') '在隔离桌面启动应用录制'
    Pick-NativeFile '选择程序…' ''
    $null = Wait-For { (Find-Name '选择程序…').Current.IsEnabled } 'returned to recording setup'
    Screenshot 'picker-cancel'
    Click-Id 'CloseButton'
    $null = Wait-For { (Find-Id 'RecordScript').Current.IsEnabled -and !(Find-Name '选择程序…') } 'record setup cancelled'
    if (Find-Id 'FinishRecording') { throw 'Recording started without application' }
    Observe 'picker' 'Cancelled without entering recording mode'
}

try {
    $script:app = Start-Process -WindowStyle Normal -FilePath $exeFile.FullName -WorkingDirectory $env:SystemRoot -PassThru `
        -RedirectStandardOutput $stdoutLog -RedirectStandardError $stderrLog
    # Windows PowerShell loses ExitCode for a redirected Start-Process without a retained handle.
    $processHandle = $script:app.Handle
    if (!$processHandle) { throw 'Cannot retain the test process handle' }
    $script:root = Wait-For { Find-AppMainWindow } 'WinUI main window'
    $null = Wait-For { $b = Find-Id 'RefreshWindows'; $b -and $b.Current.IsEnabled } 'WorkView ready'
    $script:root.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern).Resize(1280, 860)
    Start-Sleep -Milliseconds 300

    Navigate-To 'NavSettings'
    $null = Wait-For { (Find-Id 'EngineHealth').Current.Name -eq '引擎就绪' } 'engine ready'
    Navigate-To 'NavWork'
    $null = Control 'RefreshWindows'
    switch ($Case) {
        'stage2-sources' { Test-StageSources }
        'assembly-ui' { Test-Assembly }
        'variables-ui' { Test-Variables }
        'shared-ui' { Test-SharedVariables }
        'automation-ui' { Test-AutomationForms }
        'sampling-ui' { Test-Sampling }
        'properties'  { Test-Properties }
        'conditions'  { Test-Conditions }
        'navigation'  { Test-Navigation }
        'cancel'      { Test-Cancel }
        'hotkeys'     { Test-Hotkeys }
        'stop'        { Test-Stop }
        'picker'      { Test-Picker }; 'flow-ui' { Test-FlowUi }
        default       { throw "Unknown case $Case" }
    }
    Screenshot 'final'
    $script:root.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    if (!$script:app.WaitForExit(15000)) { throw 'Application did not close within 15 seconds' }
    $exitCode = 0
    if (![UiRemProbe]::GetExitCodeProcess($processHandle, [ref]$exitCode)) {
        throw "Cannot read the exit code of the test process: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
    }
    $record['app_exit_code'] = $exitCode
    if ($exitCode -ne 0) { throw "Application closed with exit code $exitCode" }
    $record.status = if ($record.unobserved.Count) { 'PARTIAL' } else { 'COMPLETED' }
} catch {
    $record.status = 'FAIL'
    $record.error = $_.Exception.Message
    $record.location = $_.ScriptStackTrace
    $record['failed_at'] = (Get-Date).ToString('o')
    try { $record['save_prompt_at_failure'] = [bool](Find-Name '是否保存并退出？') } catch {}
    try { Screenshot 'failure' } catch {}
    throw
} finally {
    if ($script:app -and -not $script:app.HasExited) {
        try {
            # A failed case can still have a dirty target. Never save it while closing the isolated fixture.
            if (Find-Name '保存目标的修改？') {
                Invoke-WinUiDialogChoice '保存目标的修改？' 'SecondaryButton' '放弃修改'
                $null = Wait-For { (Find-Id 'NavGroups').Current.IsEnabled } 'target dialog cleanup'
            }
            $record['cleanup_started'] = (Get-Date).ToString('o')
            if ($record['save_prompt_at_failure'] -and (Find-Name '是否保存并退出？')) {
                Invoke-WinUiDialogChoice '是否保存并退出？' 'SecondaryButton' '放弃修改'
            }
            $script:root.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
            $grace = [Diagnostics.Stopwatch]::StartNew()
            while (!$script:app.WaitForExit(100) -and $grace.Elapsed.TotalSeconds -lt 10) {
                if (Find-Name '是否保存并退出？') {
                    $record['save_prompt_during_close'] = (Get-Date).ToString('o')
                    # Only discard the failed fixture's unsaved draft. Closing the
                    # main window can end the process before the dialog wait returns.
                    try { Invoke-WinUiDialogChoice '是否保存并退出？' 'SecondaryButton' '放弃修改' }
                    catch { if (!$script:app.HasExited) { throw } }
                    break
                }
                if (Find-Name '保存目标的修改？') {
                    Invoke-WinUiDialogChoice '保存目标的修改？' 'SecondaryButton' '放弃修改'
                    break
                }
            }
            if (!$script:app.WaitForExit(1500)) { Stop-Process -Id $script:app.Id -Force }
        } catch {
            Stop-Process -Id $script:app.Id -Force -ErrorAction SilentlyContinue
        }
    }
    $record.finished = (Get-Date).ToString('o')
    $record | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $folder.FullName 'ui_remediation_receipt.json') -Encoding UTF8
}
if ($record.unobserved.Count) { exit 3 }
