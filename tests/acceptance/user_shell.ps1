# Run against a fresh, disposable extraction or an isolated Debug data root.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Output, [switch]$WorkspaceOnly,
      [switch]$PointCases, [switch]$SkipUpdateCheck, [string]$DataDirectory, [switch]$PortableReview)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms,System.Drawing
. (Join-Path $PSScriptRoot 'winui_dialog.ps1')
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class UserShellProbe {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int id);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X,Y; }
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point position);
    public static IntPtr At(int x,int y) { return WindowFromPoint(new Point { X=x, Y=y }); }
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
}
'@
$ae = [Windows.Automation.AutomationElement]
$scope = [Windows.Automation.TreeScope]::Descendants
$exeFile = Get-Item -LiteralPath $Exe
$folder = New-Item -ItemType Directory -Path $Output
if ((Test-Path (Join-Path $exeFile.DirectoryName 'resources/manifest/ScreenTrigger.portable.json')) -or
    (Test-Path (Join-Path $exeFile.DirectoryName 'ScreenTrigger.portable.json'))) {
    if ($PortableReview -and ($env:SIDECAR_DATA_DIR -or $env:SCREENTRIGGER_DATA_DIR -or $DataDirectory -or
        $WorkspaceOnly -or $PointCases -or $SkipUpdateCheck)) { throw 'Portable review requires a complete run with local data.' }
    if (Test-Path (Join-Path $exeFile.DirectoryName 'data')) { throw 'Use a fresh extraction.' }
} else {
    if ($PortableReview) { throw 'Portable marker missing.' }
    if (!$DataDirectory) { $DataDirectory = Join-Path $folder.FullName 'test-data' }
    if (Test-Path -LiteralPath $DataDirectory) { throw 'Use a fresh test data directory.' }
    $env:SIDECAR_DATA_DIR = [IO.Path]::GetFullPath($DataDirectory)
    $env:SCREENTRIGGER_DATA_DIR = $env:SIDECAR_DATA_DIR
}
$record = [ordered]@{exe=$exeFile.FullName; started=(Get-Date).ToString('o'); steps=@(); os=[Environment]::OSVersion.Version.ToString()}
function Observe($step) { $record.steps += $step; Write-Output $step | Out-Host }
function Find-Control([string]$value, [switch]$ByName) {
    $property = if ($ByName) { $ae::NameProperty } else { $ae::AutomationIdProperty }
    $condition = [Windows.Automation.PropertyCondition]::new($property, $value)
    $root.FindFirst($scope,$condition)
}
function Wait-For([scriptblock]$predicate, [string]$label) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        [Windows.Forms.Application]::DoEvents()
        if ($app.HasExited) { throw "App exited ($($app.ExitCode)) waiting for $label" }
        try { if ($v = & $predicate) { return $v } } catch [Windows.Automation.ElementNotAvailableException] {}
        Start-Sleep -Milliseconds 70
    } while ($timer.Elapsed.TotalSeconds -lt 35)
    throw "Timeout waiting for $label"
}
function Control([string]$id) { Wait-For { Find-Control $id } $id }
function Click-Control($el) { $el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Click-Id($id) { Click-Control (Wait-For { $el=Find-Control $id; if ($el -and $el.Current.IsEnabled) { $el } } "$id enabled") }
function Click-Name($name) { Click-Control (Wait-For { Find-Control $name -ByName } $name) }
function Set-Value($id,$value) { (Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($value) }
function Read-Value($id) { (Control $id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
function Selected-Name($id) { (Control $id).GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.Name }
function Navigate-To($id) { (Control $id).GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
function Set-Expanded($id, [bool]$expanded) {
    $pattern = (Control $id).GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expanded) { $pattern.Expand() } else { $pattern.Collapse() }
}
function Row-Control($prefix) {
    Wait-For {
        $root.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | Where-Object { $_.Current.IsEnabled -and $_.Current.AutomationId.StartsWith($prefix) } | Select-Object -First 1
    } $prefix
}
function Main-Hwnd {
    if ($script:root) {
        try { return [IntPtr]$script:root.Current.NativeWindowHandle } catch { }
    }
    return $app.MainWindowHandle
}
function Find-AppMainWindow {
    $cond = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty, $app.Id),
        [Windows.Automation.PropertyCondition]::new($ae::ClassNameProperty, 'WinUIDesktopWin32WindowClass')
    )
    $win = $ae::RootElement.FindFirst([Windows.Automation.TreeScope]::Children, $cond)
    if ($win) { return $win }
    $app.Refresh()
    if ($app.MainWindowHandle -ne [IntPtr]::Zero) {
        $el = $ae::FromHandle($app.MainWindowHandle)
        if ($el -and $el.Current.ClassName -ne 'UAC_InputIndicatorOverlayWnd') { return $el }
    }
    return $null
}
function Send-Owned($el,$keys) {
    [void][UserShellProbe]::SetForegroundWindow((Main-Hwnd))
    $null = Wait-For {
        if ($el.Current.IsEnabled -and $el.Current.IsKeyboardFocusable) {
            try { $el.SetFocus(); return $true } catch [System.Management.Automation.MethodInvocationException] { return $false }
        }
    } 'enabled keyboard control'
    $null = Wait-For { $active = 0; [void][UserShellProbe]::GetWindowThreadProcessId([UserShellProbe]::GetForegroundWindow(),[ref]$active)
        $active -eq $app.Id -and $ae::FocusedElement.Current.ProcessId -eq $app.Id } 'owned foreground and focus'
    [Windows.Forms.SendKeys]::SendWait($keys)
}
function Click-Owned($el) {
    $b = $el.Current.BoundingRectangle
    $point = [Drawing.Point]::new([int]($b.Left + $b.Width / 2),[int]($b.Top + $b.Height / 2))
    $owner = 0
    [void][UserShellProbe]::GetWindowThreadProcessId([UserShellProbe]::At($point.X,$point.Y),[ref]$owner)
    if ($owner -ne $app.Id) { throw 'Click destination does not belong to the test window' }
    $previous = [Windows.Forms.Cursor]::Position
    try {
        [Windows.Forms.Cursor]::Position = $point
        [UserShellProbe]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
        [UserShellProbe]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
    } finally { [Windows.Forms.Cursor]::Position = $previous }
}
function Screenshot($name) {
    $hwnd = Main-Hwnd
    $size = $root.Current.BoundingRectangle
    $bmp = [Drawing.Bitmap]::new([int]$size.Width,[int]$size.Height)
    $graphics = [Drawing.Graphics]::FromImage($bmp)
    $dc = $graphics.GetHdc()
    try { if (-not [UserShellProbe]::PrintWindow($hwnd,$dc,2)) { throw 'PrintWindow failed' } }
    finally { $graphics.ReleaseHdc($dc); $graphics.Dispose() }
    try { $bmp.Save((Join-Path $folder.FullName "$name.png"),[Drawing.Imaging.ImageFormat]::Png) }
    finally { $bmp.Dispose() }
}
function Start-Client {
    $script:app = Start-Process -FilePath $exeFile.FullName -WorkingDirectory $env:SystemRoot -PassThru -WindowStyle Hidden
    $null = $script:app.Handle
    $script:root = Wait-For { Find-AppMainWindow } 'first window'
    $null = Wait-For { $b = Find-Control 'RefreshWindows'; $b -and $b.Current.IsEnabled } 'ready work controls'
}
function Close-Client {
    $root.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $app.WaitForExit(15000)) { throw 'Application did not close' }
    if ($app.ExitCode -ne 0) { throw "Application exited $($app.ExitCode)" }
}
function Select-Option($id, $prefix) {
    $box = Control $id
    $item = Wait-For {
        if (-not $box.Current.IsEnabled) { return }
        $expand = $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        if ($expand.Current.ExpandCollapseState -eq 'Collapsed') { $expand.Expand() }
        $root.FindAll($scope,[Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)) |
            Where-Object { $_.Current.Name.StartsWith($prefix) } | Select-Object -First 1
    } "choice $prefix"
    $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
}
function Test-OutputDropdown($id, $buttonId) {
    $box = Control $id
    $button = Control $buttonId
    $null = Wait-For { $box.Current.IsEnabled -and $box.Current.BoundingRectangle.Width -gt 0 -and $button.Current.BoundingRectangle.Width -gt 0 } "$id layout"
    $before = $box.Current.BoundingRectangle
    $left = $button.Current.BoundingRectangle.Left
    $selected = Selected-Name $id
    Set-Expanded $id $true
    try {
        $null = Wait-For {
            $item = $box.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0]
            $item.Current.BoundingRectangle.Height -gt 0 -and -not $item.Current.IsOffscreen
        } "$id visible option"
        Start-Sleep -Milliseconds 250
        $option = $box.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()[0].Current.BoundingRectangle
        $rows = $root.FindAll($scope,[Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem))
        $tops = @($rows | Where-Object { $_.Current.Name -in @('按脚本需要','追加到 TXT','覆盖 TXT') -and -not $_.Current.IsOffscreen -and $_.Current.BoundingRectangle.Height -gt 0 } |
            ForEach-Object { $_.Current.BoundingRectangle.Top })
        $open = $box.Current.BoundingRectangle
        $shift = $button.Current.BoundingRectangle.Left - $left
        Observe "$id width $($before.Width) -> $($open.Width), button shift $shift, field bottom $($open.Bottom), selected top $($option.Top), visible row tops $($tops -join ', ')"
        if ([Math]::Abs($open.Width - $before.Width) -gt 1 -or [Math]::Abs($shift) -gt 1) { throw "$id moved its toolbar on open" }
        if ($tops.Count -eq 0) { throw "$id has no visible option bounds" }
        if ($option.Top -lt $open.Bottom -or ($tops | Measure-Object -Minimum).Minimum -lt $open.Bottom) { throw "$id covers the field instead of opening below" }
        Screenshot "$id-$selected-open"
    } finally { Set-Expanded $id $false }
    $null = Wait-For {
        $box.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState -eq 'Collapsed' -and
            (Selected-Name $id) -eq $selected
    } "$id unchanged after collapse"
}
function Confirm-FixtureSelection($fixture) {
    $overlay = Wait-For {
        $ae::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,$app.Id)) |
            Where-Object { $_.Current.Name -match '选择区域' } | Select-Object -First 1
    } 'product selection overlay'
    $from = $fixture.PointToScreen([Drawing.Point]::new(40,40))
    $to = $fixture.PointToScreen([Drawing.Point]::new(140,110))
    foreach ($p in $from,$to) {
        $owner = 0
        [void][UserShellProbe]::GetWindowThreadProcessId([UserShellProbe]::At($p.X,$p.Y),[ref]$owner)
        if ($owner -ne $app.Id) { throw 'Overlay does not own drag endpoints' }
    }
    [Windows.Forms.Cursor]::Position = $from
    Start-Sleep -Milliseconds 180
    [UserShellProbe]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    try { Start-Sleep -Milliseconds 120; [Windows.Forms.Cursor]::Position = $to; Start-Sleep -Milliseconds 180 }
    finally { [UserShellProbe]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
    $ok = Wait-For { $el=$overlay.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'ConfirmSelection'))
        if ($el -and $el.Current.IsEnabled) { $el } } 'live preview enables confirmation'
    $readout = $overlay.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'Coordinates')).Current.Name
    if ($readout -notmatch '\((-?\d+), (-?\d+)\)\s+(\d+) × (\d+) px') { throw "Missing physical selection readout: $readout" }
    $origin = $fixture.PointToScreen([Drawing.Point]::Empty)
    $x = [int]$Matches[1] - $origin.X; $y = [int]$Matches[2] - $origin.Y
    $width = [int]$Matches[3]; $height = [int]$Matches[4]
    if ($x -lt 0 -or $y -lt 0 -or $x + $width -gt 260 -or $y + $height -gt 200 -or $width -lt 10 -or $height -lt 10) { throw 'Selection left the fixture' }
    Click-Control $ok
    return [PSCustomObject]@{ X=$x; Y=$y; Width=$width; Height=$height; Readout=$readout }
}
function Set-LuaMode([bool]$enable) {
    $null = Wait-For {
        $control = Find-Control 'ScriptMode'
        if (-not $control -or -not $control.Current.IsEnabled) { return }
        try {
            $toggle = $control.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
            if (($toggle.Current.ToggleState -eq 'On') -eq $enable) { return $true }
            $toggle.Toggle()
        } catch [Windows.Automation.ElementNotAvailableException] {} catch [Windows.Automation.ElementNotEnabledException] {}
    } 'editor mode switch completed'
}
function Test-StepPoints {
    $previous = [Windows.Forms.Cursor]::Position
    try {
        foreach ($name in '鼠标点击','鼠标移动','鼠标拖拽') {
            Click-Id "AddStep_$name"
            $picks = if ($name -eq '鼠标拖拽') { 'StepPickStart','StepPickEnd' } else { 'StepPickXY' }
            foreach ($pick in $picks) {
                Click-Id $pick
                $overlay = Wait-For {
                    $ae::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,$app.Id)) |
                        Where-Object { $_.Current.Name -eq 'ScreenTrigger · 取点' } | Select-Object -First 1
                } 'owned physical point overlay'
                $rect = $overlay.Current.BoundingRectangle
                $idx = if ($pick -eq 'StepPickEnd') { 2 } else { 0 }
                $x = [int]($rect.Left + $rect.Width / 3) + 11*$idx
                $y = [int]($rect.Top + $rect.Height / 3) + 7*$idx
                [void][UserShellProbe]::SetPhysicalCursorPos($x,$y)
                $hwnd = [IntPtr]$overlay.Current.NativeWindowHandle
                $null = Wait-For {
                    $hit = [UserShellProbe]::GetAncestor([UserShellProbe]::At($x,$y),2)
                    [UserShellProbe]::GetWindow($hit,4) -eq $hwnd -and [UserShellProbe]::GetForegroundWindow() -eq $hwnd
                } 'overlay exclusively owns sample point'
                [UserShellProbe]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
                try { Start-Sleep -Milliseconds 120 } finally { [UserShellProbe]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
                $null = Wait-For { (Read-Value "StepParameter$idx") -eq "$x" -and (Read-Value "StepParameter$($idx+1)") -eq "$y" } "$name captured $x,$y"
            }
            if ($name -eq '鼠标点击') {
                Click-Id 'StepPickXY'
                $escOverlay = Wait-For {
                    $ae::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.PropertyCondition]::new($ae::ProcessIdProperty,$app.Id)) |
                        Where-Object { $_.Current.Name -eq 'ScreenTrigger · 取点' -and [IntPtr]$_.Current.NativeWindowHandle -eq [UserShellProbe]::GetForegroundWindow() } | Select-Object -First 1
                } 'owned point overlay has keyboard focus'
                [Windows.Forms.SendKeys]::SendWait('{ESC}')
                $null = Wait-For { (Control 'StepPickXY').Current.IsEnabled -and (Read-Value 'StepParameter0') -eq "$x" -and (Read-Value 'StepParameter1') -eq "$y" } 'Escape preserves existing coordinates'
            }
            if ($name -eq '鼠标拖拽') { Screenshot 'drag-points' }
            Click-Name '添加步骤'
            $null = Wait-For { Find-Control '1 步' -ByName } 'picked step committed'
            Set-LuaMode $true
            if ((Read-Value 'ScriptSource') -notmatch "$x, $y") { throw "Picked point missing from $name Lua" }
            Set-LuaMode $false
            Click-Id 'RemoveStep'
            $null = Wait-For { Find-Control '0 步' -ByName } 'next picker case'
        }
        Observe 'Physical point picking filled click, move and both drag endpoints and emitted the observed screen pixels to Lua.'
    } finally { [Windows.Forms.Cursor]::Position = $previous }
}
function Test-TargetCapture($fixture) {
    Navigate-To 'NavGroups'
    Click-Id 'SelectTargetImage'
    $captured = Confirm-FixtureSelection $fixture
    $null = Wait-For { Find-Control "$($captured.Width) × $($captured.Height) px" -ByName } 'captured target preview'
    Screenshot 'target-capture'
    Navigate-To 'NavScripts'
    Invoke-WinUiDialogChoice '保存目标的修改？' 'SecondaryButton' '放弃修改'
    $null = Control 'NewScript'
}
function Test-RegionRecording($dataRoot,$scriptId, [switch]$CaptureOnly) {
    $cursor = [Windows.Forms.Cursor]::Position
    $state = [hashtable]::Synchronized(@{})
    $fixtureRunspace = [RunspaceFactory]::CreateRunspace()
    $fixtureRunspace.ApartmentState = 'STA'
    $fixtureRunspace.Open()
    $worker = [PowerShell]::Create()
    $worker.Runspace = $fixtureRunspace
    $null = $worker.AddScript({
        param($state, $title)
        $form = [Windows.Forms.Form]::new()
        try {
            $form.Text = $title
            $form.StartPosition = 'Manual'
            $desktop = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
            $form.Location = [Drawing.Point]::new(($desktop.Left + 30),($desktop.Top + 160))
            $form.ClientSize = [Drawing.Size]::new(260,200)
            $form.BackColor = [Drawing.Color]::CornflowerBlue
            $form.TopMost = $true
            $form.add_Shown({ $state.Form = $form })
            [Windows.Forms.Application]::Run($form)
        } finally { $form.Dispose() }
    }).AddArgument($state).AddArgument("ScreenTrigger fixture $PID")
    $result = $worker.BeginInvoke()
    try {
        $fixture = Wait-For { if ($result.IsCompleted) { throw "Fixture ended: $($worker.Streams.Error)" }; $state.Form } 'responsive test window'
        if ($CaptureOnly) {
            Test-TargetCapture $fixture
            Observe 'Captured a physical rectangle in the fixture and verified the target preview.'
            return
        }
        Navigate-To 'NavWork'
        $null = Wait-For { $button=Find-Control 'RefreshWindows'; $button -and $button.Current.IsEnabled } 'work page ready'
        [void][UserShellProbe]::SetForegroundWindow($fixture.Handle)
        Click-Id 'RefreshWindows'
        Select-Option 'WorkScope' $fixture.Text
        $null = Wait-For { (Control 'WorkBackground').Current.IsEnabled } 'window permits background mode'
        Click-Id 'PickWorkRegion'
        $selected = Confirm-FixtureSelection $fixture
        $x = $selected.X; $y = $selected.Y; $width = $selected.Width; $height = $selected.Height
        $readout = $selected.Readout
        $null = Wait-For { Find-Control "已选区域　($x, $y)　$width × $height px" -ByName } 'window-client rectangle matches the physical overlay'
        (Control 'WorkBackground').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
        Select-Option 'WorkMode' '单次'
        $null = Control 'WorkScriptHotkeyButton'
        Screenshot 'work-region'
        $history = Join-Path $dataRoot 'history'
        $priorRuns = @(Get-ChildItem $history -Filter '*.json' -Recurse | ForEach-Object FullName)
        Click-Id 'StartWork'
        $null = Wait-For {
            Get-ChildItem $history -Filter '*.json' -Recurse | Where-Object { $_.FullName -notin $priorRuns } |
                ForEach-Object {
                    $run = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
                    if ($run.script_id -eq $scriptId -and $run.iteration -eq 1 -and $run.status -eq 'completed') { $run }
                }
        } 'completed one background run in the selected window region'
        Navigate-To 'NavScripts'
        foreach ($number in '01','02') {
            Click-Id 'RecordScript'
            Click-Name '开始录制'
            $null = Wait-For { (Control 'FinishRecording').Current.IsEnabled } 'recording armed'
            $inside = $fixture.PointToScreen([Drawing.Point]::new(($x + [int]($width / 2)),($y + [int]($height / 2))))
            $null = Wait-For {
                [void][UserShellProbe]::SetWindowPos($fixture.Handle,[IntPtr](-1),0,0,0,0,0x43)
                [void][UserShellProbe]::SetForegroundWindow($fixture.Handle)
                [UserShellProbe]::GetAncestor([UserShellProbe]::At($inside.X,$inside.Y),2) -eq $fixture.Handle
            } 'recording fixture visible after the scope dialog closed'
            [Windows.Forms.Cursor]::Position = $inside
            Start-Sleep -Milliseconds 150
            if ([UserShellProbe]::GetAncestor([UserShellProbe]::At($inside.X,$inside.Y),2) -ne $fixture.Handle) { throw 'Fixture moved before recording' }
            [UserShellProbe]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
            try {
                $null = Wait-For { [UserShellProbe]::GetForegroundWindow() -eq $fixture.Handle } 'verified fixture gained foreground on click'
                if ($number -eq '02') {
                    $end = $fixture.PointToScreen([Drawing.Point]::new(($x + [int]($width / 2) + 12),($y + [int]($height / 2) + 8)))
                    if ([UserShellProbe]::GetAncestor([UserShellProbe]::At($end.X,$end.Y),2) -ne $fixture.Handle) { throw 'Drag destination left fixture' }
                    [Windows.Forms.Cursor]::Position = $end
                }
                Start-Sleep -Milliseconds 100
            } finally { [UserShellProbe]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
            [Windows.Forms.Application]::DoEvents()
            $null = Wait-For { Find-Control '正在录制 · 1 个动作' -ByName } 'one recorded fixture click'
            Click-Id 'FinishRecording'
            $action = if ($number -eq '01') { '录制点击' } else { '录制拖拽' }
            $null = Wait-For { (Read-Value 'ScriptName') -eq "录制脚本$number" -and (Find-Control $action -ByName) } 'numbered recording opens in assembly'
            if ((Control 'ScriptMode').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne 'Off') { throw 'Recording opened in Lua' }
            if ($number -eq '01') {
                Screenshot 'recording'
                $step = (Control 'AssemblySteps').FindAll($scope,[Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)) |
                    Where-Object { $_.Current.Name -match '录制点击' } | Select-Object -First 1
                $step.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
                Click-Id 'EditStep'
                Set-Value 'StepParameter8' '73'
                Click-Name '应用'
                $null = Wait-For {
                    $entry = Find-Control 'AssemblySteps'
                    $entry -and $entry.Current.IsEnabled -and ($entry.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) |
                        Where-Object { $_.Current.Name -match '按住时长（ms） 73' } | Select-Object -First 1)
                } 'recorded hold edit committed'
            }
            if ($number -eq '02') {
                $dragRow = (Control 'AssemblySteps').FindAll($scope,[Windows.Automation.PropertyCondition]::new($ae::ControlTypeProperty,[Windows.Automation.ControlType]::ListItem)) |
                    Where-Object { $_.Current.Name.Contains('录制拖拽') } | Select-Object -First 1
                $dragRow.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
                Click-Id 'EditStep'
                $pathRows = (Read-Value 'StepParameter0') -split '\r\n?|\n'
                if ($pathRows.Count -lt 2 -or $pathRows[-1] -notmatch 'region relative') { throw 'The recording editor truncated a multi-point path' }
                Click-Name '应用'
            }
            Set-LuaMode $true
            $recordedSource = Read-Value 'ScriptSource'
            $call = if ($number -eq '01') { 'click_anchor' } else { 'drag_anchor' }
            if ($recordedSource -notmatch $call -or $recordedSource -notmatch 'reference_width=') { throw 'Recording lost anchor' }
            if ($number -eq '01' -and $recordedSource -notmatch ',73\)') { throw 'Visual edit did not change the recorded hold time in Lua' }
            Set-LuaMode $false
            Set-LuaMode $true
            if ((Read-Value 'ScriptSource') -cne $recordedSource) { throw 'Recorded source changed during switching' }
            Click-Id 'SaveScript'
            $null = Wait-For { Find-Control "录制脚本$number" -ByName } 'saved unique recording'
        }
        Observe 'Two real recordings opened in assembly as 01 and 02, retained anchored Lua on both switches and were saved under distinct names.'
        Navigate-To 'NavWork'
        Select-Option 'WorkScope' '显示器'
        Test-TargetCapture $fixture
        Observe 'Completed one background run in the selected window region and previewed a target captured from the fixture.'
        Observe "Confirmed physical selection $readout, checked its window-client offset and compiled one real in-scope fixture click into a Lua draft."
    } finally {
        if ($state.Form) { [void][UserShellProbe]::PostMessage($state.Form.Handle,16,[IntPtr]::Zero,[IntPtr]::Zero) }
        if (-not $result.AsyncWaitHandle.WaitOne(3000)) { $worker.Stop() }
        $worker.Dispose()
        $fixtureRunspace.Dispose()
        [Windows.Forms.Cursor]::Position = $cursor
    }
}
try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    Start-Client
    $record.ready_ms = $clock.ElapsedMilliseconds
    $record.dpi = [UserShellProbe]::GetDpiForWindow((Main-Hwnd))
    $record.display = @([Windows.Forms.Screen]::AllScreens | ForEach-Object { "$($_.DeviceName) $($_.Bounds)" })
    if ($PointCases) {
        Test-RegionRecording -CaptureOnly
        Click-Id 'NewScript'
        Set-Value 'ScriptName' '取点草稿'
        Test-StepPoints
        Click-Id 'BackScripts'
        Invoke-WinUiDialogChoice '是否保存并退出？' 'SecondaryButton' '放弃修改'
        $null = Control 'NewScript'
        Close-Client
        $record.status = 'PASS'
        return
    }
    Screenshot 'work-empty'
    if ((Control 'StartWork').Current.IsEnabled) { throw 'Empty library permits starting work' }
    Navigate-To 'NavScripts'
    foreach ($id in 'NavWork','NavMonitor','NavScripts','NavGroups','NavRecognition','NavLogs','NavAbout','NavSettings') { $null = Control $id }
    Navigate-To 'NavMonitor'
    $null = Control 'MonitorTitle'
    Navigate-To 'NavRecognition'
    $null = Control 'RecognitionLabTitle'
    Navigate-To 'NavScripts'
    $left = (Control 'NewScript').Current.BoundingRectangle.Left
    $record.content_left = $left - $root.Current.BoundingRectangle.Left
    $scale = $record.dpi / 96
    if (-not $WorkspaceOnly) {
        Click-Id 'TogglePaneButton'
        $null = Wait-For { $left - (Control 'NewScript').Current.BoundingRectangle.Left -gt 100 * $scale } 'compact icon rail'
        Navigate-To 'NavSettings'
        $null = Control 'SettingsTitle'
        $null = Wait-For { (Control 'EngineHealth').Current.Name -eq '引擎就绪' } 'engine ready in Settings'
        if ((Find-Control 'CheckUpdates') -or (Find-Control 'GroupFilter') -or (Find-Control 'RefreshLogs')) { throw 'Settings displays another page' }
        if ($root.Current.BoundingRectangle.Bottom - (Control 'NavSettings').Current.BoundingRectangle.Bottom -gt 40 * $scale) { throw 'Settings is not at the bottom' }
        Click-Id 'TogglePaneButton'
        $null = Wait-For {
            $ocr = (Control 'OcrModelLibrary').Current.BoundingRectangle
            $backup = (Control 'CatalogBackups').Current.BoundingRectangle
            $ocr.Width -gt 0 -and $backup.Width -gt 0 -and $backup.Left -gt $ocr.Left -and [Math]::Abs($ocr.Top - $backup.Top) -lt 2 * $scale
        } 'OCR left and backups right on the same row'
        $null = Wait-For {
            [Math]::Abs((Control 'StopEngine').Current.BoundingRectangle.Top - (Control 'EngineHealth').Current.BoundingRectangle.Top) -lt 24 * $scale
        } 'engine controls aligned beside the summary at full width'
        if (-not $PortableReview) {
            $migration = (Control 'DataMigrationPanel').Current.BoundingRectangle
            if ($migration.Height -le 0 -or $migration.Bottom -gt (Control 'OcrModelLibrary').Current.BoundingRectangle.Top) {
                throw 'Data migration must precede the settings form'
            }
        }
        Screenshot 'settings-wide'
        $window = $root.GetCurrentPattern([Windows.Automation.TransformPattern]::Pattern)
        $window.Resize(660 * $scale, 540 * $scale)
        $null = Wait-For {
            $ocr = (Control 'OcrModelLibrary').Current.BoundingRectangle
            $backup = (Control 'CatalogBackups').Current.BoundingRectangle
            $ocr.Width -gt 0 -and $backup.Width -gt 0 -and $backup.Top -gt $ocr.Top -and [Math]::Abs($ocr.Left - $backup.Left) -lt 2 * $scale
        } 'stacked settings cards in a narrow window'
        Screenshot 'settings-narrow'
        $window.Resize(1060 * $scale, 720 * $scale)
        Click-Id 'Diagnostics'
        $null = Wait-For { (Control 'EngineDiagnostics').Current.Name -match '配置修订' } 'inline engine diagnostics'
        Click-Id 'RefreshDiagnostics'
        $null = Wait-For { (Control 'EngineDiagnostics').Current.Name -match '进程树托管' } 'refreshed diagnostics'
        Screenshot 'settings-diagnostics'
        Click-Id 'Diagnostics'
        Set-Expanded 'EngineCapabilitiesPanel' $true
        $null = Control 'Capability_ocr'
        $null = Control 'Capability_lua_script'
        if ((Control 'InspectModels').Current.IsEnabled) {
            Click-Id 'InspectModels'
            $null = Wait-For {
                $list = Find-Control 'InstalledModels'
                if ($list -and $list.Current.Name -match '语言|OCR 模型') {
                    $record.installed_models = $list.Current.Name
                    return $true
                }
            } 'OCR model manifest contents'
            $null = Wait-For {
                $list = Find-Control 'InstalledModels'
                $bounds = $list.Current.BoundingRectangle
                $record.models_bounds = $bounds.ToString()
                !$list.Current.IsOffscreen -and $bounds.Height -gt 0 -and
                    $bounds.Top -ge $root.Current.BoundingRectangle.Top -and $bounds.Bottom -le $root.Current.BoundingRectangle.Bottom
            } 'OCR model manifests inside window'
            Screenshot 'settings-capabilities'
            Click-Id 'InspectModels'
            $null = Wait-For {
                $list = Find-Control 'InstalledModels'
                (!$list -or !$list.Current.Name) -and (Find-Control 'InspectModels').Current.Name -eq '查看 OCR 模型'
            } 'model inspection closed'
            Observe 'Engine capabilities list OCR and Lua. The installed-model inspection opens and closes.'
        } else { Observe 'Engine capabilities list OCR and Lua. Model inspection is disabled when OCR is unavailable.' }
        Set-Expanded 'EngineCapabilitiesPanel' $false
        Set-Expanded 'OcrModelLibrary' $true
        $null = Control 'OcrPipelines'
        $null = Control 'ImportOcrModel'
        $null = Control 'RemoveOcrModel'
        Click-Name '刷新状态'
        $null = Wait-For { (Control 'ModelInfo').Current.Name -match 'PP-OCR' } 'offline OCR model status'
        Set-Expanded 'OcrModelLibrary' $false
        $fields = [ordered]@{
            general = 'language','theme'; recognition = 'default_frequency_hz','default_threshold','rgb_tolerance_r','rgb_tolerance_g','rgb_tolerance_b','hsv_tolerance_h','hsv_tolerance_s','hsv_tolerance_v','ocr_model_id','ocr_min_confidence','model_directory'
            capture = 'preview_hz','png_compression_level'; input = 'allow_exit','move_duration_ms','type_interval_ms'; execution = 'total_timeout_ms'
            hotkeys = 'start_selection','stop_script','pause_script'; logging = 'level','rotate_bytes','file_count'
        }
        foreach ($group in $fields.Keys) {
            Set-Expanded "SettingGroup_$group" $true
            foreach ($field in $fields[$group]) { $null = Control "Setting_${group}_$field" }
            Set-Expanded "SettingGroup_$group" $false
        }
        Set-Expanded 'SettingGroup_recognition' $true
        $field = 'Setting_recognition_model_directory'
        $original = Read-Value $field
        Set-Value $field 'models-draft'
        Navigate-To 'NavAbout'
        Invoke-WinUiDialogChoice '保存设置的修改？' 'CloseButton' '取消' 'CancelSettings'
        $null = Wait-For {
            (Find-Control 'CancelSettings').Current.IsEnabled -and (Read-Value $field) -eq 'models-draft'
        } 'cancel navigation preserves editable draft'
        Click-Id 'CancelSettings'
        Set-Expanded 'SettingGroup_recognition' $true
        if ((Read-Value $field) -ne $original) { throw 'Undo did not restore the model directory' }
        Observe 'CancelSettings was enabled after the navigation prompt and restored the model directory.'
        Set-Value $field 'models-settings-test'
        Click-Id 'SaveSettings'
        $null = Wait-For { (Control 'SettingsFeedback').Current.Name -match '设置已保存' } 'saved settings'
        Click-Id 'ReloadSettings'
        Set-Expanded 'SettingGroup_recognition' $true
        if ((Read-Value $field) -ne 'models-settings-test') { throw 'Reload did not read the saved setting' }
        Click-Id 'ResetSettings'
        Invoke-WinUiDialogChoice '恢复默认设置？' 'PrimaryButton' '恢复设置'
        $null = Wait-For { (Control 'SettingsFeedback').Current.Name -match '已恢复默认设置' } 'reset settings'
        Click-Id 'StopEngine'
        $null = Wait-For { (Control 'StartEngine').Current.IsEnabled -and -not (Find-Control 'SaveSettings') } 'stopped engine and disabled configuration'
        Click-Id 'StartEngine'
        $null = Wait-For { (Control 'StopEngine').Current.IsEnabled -and (Find-Control 'SaveSettings') } 'engine restart with fresh configuration'
        if (-not $PortableReview) {
            Navigate-To 'NavMonitor'
            Test-OutputDropdown 'MonitorOutputMode' 'PickMonitorOutput'
            $initialWidth = (Control 'MonitorOutputMode').Current.BoundingRectangle.Width
            Select-Option 'MonitorOutputMode' '覆盖 TXT'
            $null = Wait-For { (Selected-Name 'MonitorOutputMode') -eq '覆盖 TXT' } 'shorter TXT selection'
            Test-OutputDropdown 'MonitorOutputMode' 'PickMonitorOutput'
            if ((Control 'MonitorOutputMode').Current.BoundingRectangle.Width -lt $initialWidth - 1) { throw 'Shorter TXT selection shrank the field' }
            Select-Option 'MonitorOutputMode' '按脚本需要'
        }
        Navigate-To 'NavScripts'
        $null = Wait-For { [Math]::Abs((Control 'NewScript').Current.BoundingRectangle.Left - $left) -lt 2 * $scale } 'expanded navigation'
        Observe 'Bottom Settings preserves the shell navigation. OCR and backups are side by side at full width and stack when narrow.'
        Observe 'All settings fields open. Draft cancellation, undo, save, reload and reset work. Engine diagnostics refresh, and stop/start reloads the settings session.'
    }
    Screenshot 'scripts-empty'
    Click-Id 'RecordScript'
    Click-Name '开始录制'
    $null = Control 'FinishRecording'
    Click-Id 'CancelRecording'
    $null = Wait-For { (Control 'RecordScript').Current.IsEnabled } 'recording cancelled'
    Click-Id 'NewScript'
    Set-Value 'ScriptName' '窗口测试'
    foreach ($label in '鼠标点击','鼠标移动','鼠标拖拽','鼠标滚动','键盘按键','输入文本','等待','等待目标','目标识别','点击目标','颜色识别','OCR 识别','OCR 导出') { $null = Control "AddStep_$label" }
    Test-StepPoints
    Click-Id 'AddStep_等待'
    Set-Value 'StepParameter0' '125'
    Click-Name '添加步骤'
    $null = Wait-For { Find-Control '1 步' -ByName } 'delay inserted'
    Click-Id 'AddStep_OCR 识别'
    $null = Wait-For { Find-Control '2 步' -ByName } 'OCR inserted'
    $null = Wait-For { $row = Find-Control '125 ms' -ByName; $row -and $row.Current.BoundingRectangle.Width -gt 0 } 'visible step parameter'
    Start-Sleep -Milliseconds 350
    Screenshot 'assembly'
    (Control 'ScriptMode').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    if ((Read-Value 'ScriptSource') -notmatch 'wait\(0\.125\)' -or (Read-Value 'ScriptSource') -notmatch 'ocr\(') { throw 'Assembly did not emit Lua' }
    $custom = "log('user-shell'); wait(4); log('still-running'); wait(20)"
    Set-Value 'ScriptSource' $custom
    (Control 'ScriptMode').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    (Control 'ScriptMode').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle()
    if ((Read-Value 'ScriptSource') -cne $custom) { throw 'Mode switch modified handwritten Lua' }
    Screenshot 'lua'
    Click-Id 'BackScripts'
    Invoke-WinUiDialogChoice '是否保存并退出？' 'CloseButton' '继续编辑'
    Click-Id 'BackScripts'
    Invoke-WinUiDialogChoice '是否保存并退出？' 'PrimaryButton' '保存并退出'
    $edit = Row-Control 'Edit_'
    $rowId = $edit.Current.AutomationId.Substring(5)
    if ((Find-Control "Run_$rowId") -or (Find-Control "Key_$rowId")) { throw 'Library retained a run or hotkey control' }
    Observe 'Recording cancellation, assembly palette, editable delay, Lua conversion, custom source round-trip and save-on-exit passed.'
    Navigate-To 'NavWork'
    $null = Wait-For { (Selected-Name 'WorkScript') -eq '窗口测试' } 'saved script in Work'
    $null = Wait-For {
        $start = Find-Control 'StartWork'
        $start -and $start.Current.IsEnabled -and -not $start.Current.IsOffscreen
    } 'visible enabled StartWork'
    Start-Sleep -Milliseconds 400
    Screenshot 'work-ready'
    if (-not $PortableReview -and -not $WorkspaceOnly) {
        $area = (Control 'WorkScope').Current.BoundingRectangle
        $refresh = (Control 'RefreshWindows').Current.BoundingRectangle
        $hotkey = (Control 'WorkScriptHotkeyButton').Current.BoundingRectangle
        # $Output is the string path parameter. Keep the rectangle in a distinct, typed variable.
        [Windows.Rect]$outputModeBounds = (Control 'OutputMode').Current.BoundingRectangle
        $pick = (Control 'PickWorkOutput').Current.BoundingRectangle
        # WinUI includes the ComboBox focus border (HighlightBackground, Margin="-4") in UIA.
        # Measure the inset on the headerless TXT row. WorkScope's height also includes its header.
        $inset = ($outputModeBounds.Height - $pick.Height) / 2
        Observe "Work UIA (x,y,w,h): scope=$area refresh=$refresh hotkey=$hotkey output=$outputModeBounds pick=$pick inset=$inset scale=$scale"
        if ($inset -lt 0 -or $inset -gt 4 * $scale + 1) { throw 'Unexpected ComboBox focus border size' }
        if ($refresh.Left -lt ($area.Right - $inset) -or [Math]::Abs($refresh.Bottom - ($area.Bottom - $inset)) -gt 2 * $scale) { throw 'Scope actions are misaligned' }
        if (($outputModeBounds.Left + $inset) -lt $hotkey.Right -or [Math]::Abs(($outputModeBounds.Top + $inset) - $hotkey.Top) -gt 2 * $scale) { throw 'Hotkey and TXT output are misaligned' }
        Test-OutputDropdown 'OutputMode' 'PickWorkOutput'
    }
    Click-Id 'StartWork'
    $null = Wait-For { (Control 'StartWork').Current.Name -eq '停止' } 'accepted run'
    Navigate-To 'NavLogs'
    $null = Wait-For { (Selected-Name 'ExecutionRuns') -match '窗口测试 · 运行中' -and
                        (Control 'LogEntries').Current.Name -match 'user-shell' } 'named live run'
    $null = Wait-For { (Control 'LogEntries').Current.Name -match 'still-running' } 'updated live log'
    $categoryBounds = (Control 'Category').Current.BoundingRectangle
    $runsBounds = (Control 'ExecutionRuns').Current.BoundingRectangle
    if ([Math]::Abs($categoryBounds.Top - $runsBounds.Top) -gt 3*$scale -or $runsBounds.Left -lt $categoryBounds.Right -or $runsBounds.Left-$categoryBounds.Right -gt 20*$scale) { throw 'Execution picker is not beside log category' }
    Observe 'The execution selector is on the same toolbar row immediately to the right of the log category.'
    Screenshot 'logs-running'
    Navigate-To 'NavWork'
    Click-Id 'StartWork'
    $null = Wait-For { (Control 'WorkStatus').Current.Name -match '已停止' } 'stopped via Work'
    Observe 'Started a saved Lua script from Work, followed its live log and stopped it after returning from Logs.'
    Navigate-To 'NavScripts'
    Click-Id "Edit_$rowId"
    Set-LuaMode $true
    $null = Wait-For { (Read-Value 'ScriptSource') -eq $custom } 'loaded source'
    Set-Value 'ScriptSource' 'return 77'
    Click-Id 'BackScripts'
    Invoke-WinUiDialogChoice '是否保存并退出？' 'SecondaryButton' '放弃修改'
    Click-Id "Edit_$rowId"
    Set-LuaMode $true
    if ((Read-Value 'ScriptSource') -ne $custom) { throw 'Discard modified stored source' }
    Set-Value 'ScriptSource' 'return 42'
    Click-Id 'SaveScript'
    $null = Control 'NewScript'
    Navigate-To 'NavWork'
    Select-Option 'WorkMode' '指定次数'
    $count = Control 'WorkCount'
    $entry = $count.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty,'InputBox'))
    $entry.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('3')
    Send-Owned $entry '{ENTER}'
    Click-Id 'StartWork'
    $null = Wait-For { (Control 'WorkStatus').Current.Name -match '已完成' } 'counted run completes'
    $dataRoot = if ($env:SIDECAR_DATA_DIR) { $env:SIDECAR_DATA_DIR } else { Join-Path $exeFile.DirectoryName 'data' }
    $null = Wait-For {
        Get-ChildItem -LiteralPath (Join-Path $dataRoot 'history') -Filter '*.json' -Recurse |
            ForEach-Object { $summary = Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
                if ($summary.script_id -eq $rowId -and $summary.iteration -eq 3 -and $summary.status -eq 'completed') { $summary } }
    } 'three persisted iterations'
    Observe 'Verified the completed three-iteration run in the persisted execution history.'
    Test-RegionRecording $dataRoot $rowId
    Navigate-To 'NavSettings'
    Set-Expanded 'CatalogBackups' $true
    Click-Id 'CreateBackup'
    $null = Wait-For { (Control 'SettingsFeedback').Current.Name -match '备份已保存' } 'catalog backup created'
    Click-Id 'PreviewRestore'
    Invoke-WinUiDialogChoice '恢复这些目标与脚本？' 'CloseButton' '取消'
    $null = Wait-For { (Control 'SettingsFeedback').Current.Name -match '已取消恢复' } 'backup restore cancelled'
    Click-Id 'PreviewRestore'
    Invoke-WinUiDialogChoice '恢复这些目标与脚本？' 'PrimaryButton' '确认恢复'
    $null = Wait-For { (Control 'SettingsFeedback').Current.Name -match '已恢复，当前 generation' } 'catalog backup restored'
    Observe 'User Settings creates a catalog backup and previews, cancels and confirms its restore.'
    Navigate-To 'NavGroups'
    $null = Control 'TargetTree'
    Click-Id 'NewGroup'
    Set-Value 'GroupName' '测试目标组'
    Click-Name '保存'
    $null = Wait-For { (Selected-Name 'TargetGroup') -eq '测试目标组' } 'group created'
    Click-Id 'RenameButton'
    Set-Value 'GroupName' '游戏窗口'
    Click-Name '保存'
    $null = Wait-For { (Selected-Name 'TargetGroup') -eq '游戏窗口' } 'group renamed'
    $samplePath = Join-Path $folder.FullName 'target.png'
    $bitmap = [Drawing.Bitmap]::new(40,30)
    try { $bitmap.SetPixel(7,5,[Drawing.Color]::Blue); $bitmap.Save($samplePath,[Drawing.Imaging.ImageFormat]::Png) }
    finally { $bitmap.Dispose() }
    Add-Type -Path (Join-Path $PSScriptRoot '../../tools/probes/windows/PickerFixture.cs')
    Set-Value 'TargetName' '测试样本'
    Click-Id 'ImportTargetImage'
    $picker = Wait-For {
        $owned = $root.FindFirst($scope,[Windows.Automation.PropertyCondition]::new($ae::ClassNameProperty,'#32770'))
        if ($owned) { return $owned }
        $ae::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $_.Current.ClassName -eq '#32770' -and [OwnedWindow]::GetWindow([IntPtr]$_.Current.NativeWindowHandle,4) -eq (Main-Hwnd) } |
            Select-Object -First 1
    } 'owned file picker'
    $dialogHandle = [IntPtr]$picker.Current.NativeWindowHandle
    if (-not [OwnedWindow]::SetFilename($dialogHandle,$samplePath) -or
        -not [OwnedWindow]::PostMessage($dialogHandle,273,[IntPtr]1,[IntPtr]::Zero)) { throw 'Native target image picker failed' }
    $null = Wait-For { Find-Control '40 × 30 px' -ByName } 'decoded image preview'
    Click-Id 'SaveTarget'
    $null = Wait-For { Find-Control '#1　测试样本' -ByName } 'saved target in tree'
    Screenshot 'groups'
    Click-Id 'NewTarget'
    $null = Wait-For { (Read-Value 'TargetName') -eq '' } 'fresh target draft'
    $node = Wait-For { Find-Control '#1　测试样本' -ByName } 'saved target node'
    [void][UserShellProbe]::SetForegroundWindow((Main-Hwnd))
    Click-Owned $node
    $null = Wait-For { (Read-Value 'TargetName') -eq '测试样本' -and (Find-Control '40 × 30 px' -ByName) } 'reopened stored image preview'
    foreach ($destination in '未分组','游戏窗口') {
        Select-Option 'TargetGroup' $destination
        Click-Id 'SaveTarget'
        $null = Wait-For { Find-Control '已保存目标 #1　·　40 × 30 px' -ByName } 'move saved'
        Click-Id 'NewTarget'
        $null = Wait-For { (Read-Value 'TargetName') -eq '' } 'cleared target editor'
        Click-Owned (Wait-For { Find-Control '#1　测试样本' -ByName } 'moved target')
        $null = Wait-For { (Read-Value 'TargetName') -eq '测试样本' -and (Selected-Name 'TargetGroup') -eq $destination } 'persisted group move'
    }
    Observe 'Moved the saved target to Ungrouped and back to its named group, reopening it after each save.'
    Click-Id 'DeleteButton'
    Click-Id 'PrimaryButton'
    $null = Wait-For { (Selected-Name 'TargetGroup') -eq '未分组' } 'group deleted'
    Observe 'Created and renamed a group, imported a real PNG, saved the target and reopened its persistent preview.'
    if ($PortableReview) {
        Navigate-To 'NavWork'
        $textPath = Join-Path $folder.FullName '便携复验.txt'
        Click-Id 'PickWorkOutput'
        $dialog = Wait-For {
            $handle = [OwnedWindow]::GetForegroundWindow()
            if ($handle -eq [IntPtr]::Zero) { return }
            $win = $ae::FromHandle($handle)
            if ($win.Current.ProcessId -eq $app.Id -and $win.Current.Name -match '写入的 TXT') { $handle }
        } 'owned TXT save dialog'
        $null = Wait-For { [OwnedWindow]::FinishTextPicker($dialog, $textPath) } 'TXT filename and save button'
        $null = Wait-For { (Control 'WorkOutputPath').Current.Name -eq $textPath } 'Work TXT path'
        Screenshot 'work-txt'
        Click-Name '清除 TXT 保存位置'
        $null = Wait-For { (Control 'WorkOutputPath').Current.Name -eq '尚未选择文件' } 'cleared TXT path'
        Observe 'Selected and cleared a disposable TXT path in Work without dispatching a write.'
    }
    Navigate-To 'NavLogs'
    $null = Wait-For { $el=Find-Control 'LogEntries'; $el -and $el.Current.Name -match 'user-shell|running|cancelled|completed' } 'execution logs'
    Screenshot 'logs'
    Navigate-To 'NavAbout'
    $null = Wait-For {
        $update = (Control 'CheckUpdates').Current.BoundingRectangle
        $window = $root.Current.BoundingRectangle
        [Math]::Abs($update.Left - $window.Left - $record.content_left) -le 2 * $scale -and
            $window.Bottom - $update.Bottom -le 40 * $scale
    } 'Check Updates anchored to the lower left'
    $titles = $root.FindAll($scope,[Windows.Automation.PropertyCondition]::new($ae::NameProperty,'关于'))
    $contentStart = $root.Current.BoundingRectangle.Left + $record.content_left
    if ($titles | Where-Object { $_.Current.BoundingRectangle.Left -ge $contentStart }) { throw 'Duplicate About heading' }
    foreach ($name in '欢迎使用测试版本','打开项目主页','打开问题反馈','打开更新日志') { $null = Wait-For { Find-Control $name -ByName } $name }
    Screenshot 'about'
    if (-not $SkipUpdateCheck) {
        Click-Id 'CheckUpdates'
        $message = Wait-For { $s=(Control 'UpdateResult').Current.Name; if ($s -and $s -notmatch '正在') { $s } } 'update check result'
        $record.update_result = $message
    }
    Observe 'Loaded saved source, discarded changes, saved edits, opened the groups, history and about pages.'
    Close-Client
    Start-Client
    Navigate-To 'NavScripts'
    Click-Id "Edit_$rowId"
    if ((Read-Value 'ScriptSource') -ne 'return 42') { throw 'Saved source did not persist' }
    Click-Id 'BackScripts'
    Click-Id "Delete_$rowId"
    $null = Wait-For { -not (Find-Control "Edit_$rowId") } 'direct deletion and empty list'
    Navigate-To 'NavLogs'
    $null = Wait-For { (Selected-Name 'ExecutionRuns') -match '窗口测试 · 已完成' } 'deleted script retains its name in history'
    Close-Client
    if ($PortableReview) {
        $history = Join-Path $dataRoot 'history'
        Copy-Item -LiteralPath $history -Destination (Join-Path $folder.FullName 'history') -Recurse
    }
    Observe 'Restart preserved the saved Lua source. Direct delete restored the empty library.'
    $record.status = 'PASS'
} catch {
    $record.status='FAIL'
    $record.error=$_.Exception.Message
    if ($root -and $app -and -not $app.HasExited) {
        try {
            $cancel = Find-Control 'CancelSettings'
            $record.cancel_settings = if ($cancel) {
                @{enabled=$cancel.Current.IsEnabled; offscreen=$cancel.Current.IsOffscreen; name=$cancel.Current.Name}
            } else { 'missing' }
        } catch {}
        $record.tree = @($root.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) | ForEach-Object { "$($_.Current.AutomationId)  $($_.Current.Name)" } | Select-Object -First 100)
        try { Screenshot 'failure' } catch {}
    }
    throw
} finally {
    if ($app -and -not $app.HasExited) { $app.Kill(); [void]$app.WaitForExit(5000) }
    $record.finished = (Get-Date).ToString('o')
    $record | ConvertTo-Json -Depth 5 | Out-File -Encoding utf8 -LiteralPath (Join-Path $folder.FullName 'window.json')
}
