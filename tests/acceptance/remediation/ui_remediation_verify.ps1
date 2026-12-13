# Run one isolated WinUI scenario, preserving its own catalog and observations.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string]$Seed,
    [Parameter(Mandatory)][string]$Case,
    [Parameter(Mandatory)][string]$Output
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
        try { if ($v = & $pred) { return $v } } catch [Windows.Automation.ElementNotAvailableException] {}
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
            $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
            return $true
        }
    } "$listId : $pattern"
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
        Click-Id 'CheckLua'
        $null = Wait-For { Find-Name '语法检查通过' } 'syntax valid'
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
    Click-Id 'CheckLua'
    $null = Wait-For { Find-Name '语法检查通过' } 'variable syntax valid'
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

function Test-TemplateFocus($id) {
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
    if (!(Test-TemplateFocus $id)) {
        # Some WinUI peers hide the TextBox. Traverse the real form tab order,
        # stopping at the requested field, never typing into a different one.
        (Control 'ConditionLeafId').SetFocus()
        $null = Wait-For { Test-TemplateFocus 'ConditionLeafId' } 'condition ID focused'
        for ($i = 0; $i -lt 8 -and !(Test-TemplateFocus $id); $i++) {
            if ([UiRemProbe]::GetForegroundWindow() -ne [IntPtr]$script:root.Current.NativeWindowHandle -or
                $ae::FocusedElement.Current.ProcessId -ne $script:app.Id) { throw "Lost focus before $id" }
            $previous = $ae::FocusedElement
            [Windows.Forms.SendKeys]::SendWait('{TAB}')
            $null = Wait-For { ![Windows.Automation.Automation]::Compare($ae::FocusedElement, $previous) } 'field focus changed'
        }
    }
    $null = Wait-For { Test-TemplateFocus $id } "$id keyboard focus"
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
        'assembly-ui' { Test-Assembly }
        'properties'  { Test-Properties }
        'conditions'  { Test-Conditions }
        'navigation'  { Test-Navigation }
        'cancel'      { Test-Cancel }
        'hotkeys'     { Test-Hotkeys }
        'stop'        { Test-Stop }
        'picker'      { Test-Picker }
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
            $script:root.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
            $grace = [Diagnostics.Stopwatch]::StartNew()
            while (!$script:app.WaitForExit(100) -and $grace.Elapsed.TotalSeconds -lt 10) {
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
