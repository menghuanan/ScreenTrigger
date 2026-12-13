# Shared by both UIA drivers. Match only the dialog in this isolated application.
function Invoke-WinUiDialogChoice([string]$title, [string]$buttonId, [string]$caption, [string]$readyId = '') {
    $titleCondition = [Windows.Automation.PropertyCondition]::new($ae::NameProperty, $title)
    $buttonCondition = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty, $buttonId),
        [Windows.Automation.PropertyCondition]::new($ae::NameProperty, $caption)
    )
    $button = Wait-For {
        $heading = $script:root.FindFirst($scope, $titleCondition)
        if (!$heading -or $heading.Current.IsOffscreen) { return }
        $matchesInWindow = @($script:root.FindAll($scope, $buttonCondition) | Where-Object {
            $_.Current.ProcessId -eq $script:app.Id -and !$_.Current.IsOffscreen -and
            $_.Current.IsEnabled -and $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button
        })
        if ($matchesInWindow.Count -eq 1) { $matchesInWindow[0] }
    } "dialog '$title' -> $buttonId '$caption'"
    # Do not count the gap between two popups as success. A cancelled navigation
    # must leave the original editor enabled, with no replacement dialog.
    $entry = [ordered]@{ title=$title; button=$buttonId; caption=$caption; requested=(Get-Date).ToString('o') }
    if (!$record.Contains('dialogs')) { $record['dialogs'] = @() }
    $record['dialogs'] += $entry
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $entry['invoked'] = (Get-Date).ToString('o')
    $absent = [Diagnostics.Stopwatch]::new()
    $null = Wait-For {
        if ($script:root.FindFirst($scope, $titleCondition) -or $script:root.FindFirst($scope, $buttonCondition)) {
            if ($absent.IsRunning) {
                $entry['reappeared'] = (Get-Date).ToString('o')
                throw "Dialog reappeared after $buttonId ($title)"
            }
            return
        }
        if (!$absent.IsRunning) { $absent.Start() }
        if ($readyId) {
            $editor = $script:root.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($ae::AutomationIdProperty, $readyId))
            if (!$editor -or !$editor.Current.IsEnabled) { return }
        }
        $absent.ElapsedMilliseconds -ge 350
    } "dialog '$title' dismissed after $buttonId, ready: $readyId"
    $entry['dismissed'] = (Get-Date).ToString('o')
    Write-Host "Dialog dismissed: $title -> $buttonId ($caption)"
}
