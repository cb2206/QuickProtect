# Installs the built Windows installer for real and checks what a user relies on:
# an update and an uninstall both end a running app, and an uninstall removes
# all but the user's settings.
#   powershell -File dotnet/scripts/test-installer.ps1 [-Released <installer>]
# With -Released it also updates that older version while it runs.
# Meant for CI (ci-dotnet.yml): it writes settings and installs for the current
# user, so it refuses to run where QuickProtect is already in use. It removes
# both again.

param([string]$Released)

$ErrorActionPreference = "Stop"
$setup = Get-ChildItem (Join-Path (Split-Path -Parent $PSScriptRoot) "dist\QuickProtect-Setup-*-win-x64.exe") | Select-Object -First 1
if (-not $setup) { throw "No installer in dotnet/dist; run package-windows.ps1 first." }

$app = Join-Path $env:LOCALAPPDATA "Programs\QuickProtect"
$exe = Join-Path $app "QuickProtect.exe"
$data = Join-Path $env:LOCALAPPDATA "QuickProtect"
$alerts = Join-Path $data "alerts"
$config = Join-Path $env:APPDATA "QuickProtect"
$run = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$keys = @(
    "HKCU:\Software\Classes\AppUserModelId\QuickProtect.Alerts",
    "HKCU:\Software\Classes\quickprotect-alert",
    "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{9C2E7B44-31D8-4F1A-A9E3-6B0C54D7F8A1}_is1"
)
if (Get-ItemProperty $run -Name QuickProtect -ErrorAction SilentlyContinue) { throw "QuickProtect starts at login here." }
foreach ($used in @($app, $data, $config) + $keys) {
    if (Test-Path $used) { throw "QuickProtect is already in use here ($used)." }
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("qp-installer-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory $work | Out-Null
$failures = @()
$output = ""

function Check([string]$what, [bool]$ok) {
    Write-Host ("  {0}  {1}" -f $(if ($ok) { "ok    " } else { "FAILED" }), $what)
    if (-not $ok) { $script:failures += $what }
}

function Wait-Until([scriptblock]$condition, [int]$seconds) {
    $until = (Get-Date).AddSeconds($seconds)
    while (-not (& $condition)) {
        if ((Get-Date) -gt $until) { return $false }
        Start-Sleep -Milliseconds 100
    }
    return $true
}

# The app from the install folder; another program may have the same name.
function Get-App { @(Get-Process QuickProtect -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) }

# -Older: the running app is a released version, which may have to be killed.
function Invoke-Timed([string]$name, [string]$file, [switch]$Older) {
    $log = Join-Path $work "$name.log"
    $ran = (Get-App).Count -gt 0
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process $file -PassThru -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CURRENTUSER", "/LOG=`"$log`""
    $null = $process.Handle # or the exit code is lost
    if ($ran) {
        $gone = Wait-Until { (Get-App).Count -eq 0 } 60
        Write-Host ("  the app was gone after {0:n1} s" -f $clock.Elapsed.TotalSeconds)
        Check "the app ends" $gone
        if (-not $Older) { Check "it ends soon" ($clock.Elapsed.TotalSeconds -lt 15) }
        $said = if (Test-Path $output) { Get-Content $output -Raw } else { "" }
        [regex]::Matches($said, '(?m)^\[Quit\].*$') | ForEach-Object { Write-Host "    app | $($_.Value.Trim())" }
        # Killed instead, it would leave its video streams open on the console.
        if (-not $Older) { Check "it quit by itself" ($said -match '\[Quit\] cleaned up') }
    }
    if ($process.WaitForExit(120000)) { Check "$name succeeds (exit code $($process.ExitCode))" ($process.ExitCode -eq 0) }
    else { $process.Kill(); Check "$name ends within two minutes" $false }
    # An uninstaller goes on for a moment in a copy of itself.
    Check "$name is complete" (Wait-Until { (Test-Path $log) -and ((Get-Content $log -Raw) -match 'Log closed\.') } 30)
    $text = if (Test-Path $log) { Get-Content $log -Raw } else { "" }
    [regex]::Matches($text, '(?im)^.*(The Restart Manager|RmShutdown returned|shutting down|could not be shut|QuickProtect (is|has)|exception|failed|need to restart).*$') |
        Select-Object -First 12 | ForEach-Object { Write-Host "    | $($_.Value.Trim())" }
    Check "$name needs no restart of Windows" ($text -match 'Need to restart Windows\? No')
}

function Start-App([string[]]$arguments, [switch]$Older, [int]$Age = 3000, [switch]$Plain) {
    # Set up, with one camera on Notification: that makes the app register with Windows.
    New-Item -ItemType Directory $config -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $config "preferences.json"),
        '{"unifi.ipAddress":"127.0.0.1:9","unifi.hasCompletedOnboarding":true,"unifi.autoStartPromptShown":true,"unifi.alertModes":{"cam1":"notification"}}')
    # Written again on every start, once the app's windows are there.
    if (Test-Path $keys[0]) { Remove-Item $keys[0] -Recurse -Force }
    $script:output = Join-Path $work ("app-" + [Guid]::NewGuid().ToString("N") + ".txt")
    $more = if ($arguments) { @{ ArgumentList = $arguments } } else { @{} }
    # Plain: as Explorer starts it, which leaves nothing to read.
    if ($Plain -or $Older) { Start-Process $exe @more } else { Start-Process $exe -RedirectStandardOutput $output @more }
    if ($Older) { Check "the released app starts" (Wait-Until { (Get-App).Count -gt 0 } 60) }
    else { Check "the app starts and registers for notifications" (Wait-Until { (Get-App) -and (Test-Path $keys[0]) -and (Test-Path $alerts) } 60) }
    Start-Sleep -Milliseconds $Age # by default past its start, with its tray icon or panel up
    Check "the app keeps running" ((Get-App).Count -eq 1)
}

# What Windows asks every app before it signs the user out. Nobody is signed out here.
Add-Type -Namespace QuickProtect -Name SignOut -MemberDefinition @"
    private delegate bool Each(System.IntPtr window, System.IntPtr state);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(Each each, System.IntPtr state);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(System.IntPtr window, out int process);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int GetClassName(System.IntPtr window, System.Text.StringBuilder name, int size);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern System.IntPtr SendMessageTimeout(System.IntPtr window, uint message, System.IntPtr w, System.IntPtr l, uint flags, uint wait, out System.IntPtr result);
    public static string Ask(int app) {
        string answer = "no window to ask";
        EnumWindows((window, state) => {
            int process; GetWindowThreadProcessId(window, out process);
            var name = new System.Text.StringBuilder(256); GetClassName(window, name, 256);
            if (process != app || !name.ToString().StartsWith("AvaloniaMessageWindow")) return true;
            System.IntPtr result;
            var sent = SendMessageTimeout(window, 0x11, System.IntPtr.Zero, new System.IntPtr(unchecked((int)0x80000000)), 0, 20000, out result);
            answer = sent == System.IntPtr.Zero ? "no answer" : result == System.IntPtr.Zero ? "no" : "yes";
            return false;
        }, System.IntPtr.Zero);
        return answer;
    }
"@

function Request-SignOut {
    $answer = [QuickProtect.SignOut]::Ask((Get-App)[0].Id)
    Write-Host "  may Windows sign out? The app says: $answer"
    return $answer
}

# The way Setup and the uninstaller close it.
Add-Type -Namespace QuickProtect -Name RestartManager -MemberDefinition @"
    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int RmStartSession(out uint session, int flags, System.Text.StringBuilder key);
    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern int RmRegisterResources(uint session, uint files, string[] names, uint apps, System.IntPtr app, uint services, string[] service);
    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")] private static extern int RmShutdown(uint session, uint flags, System.IntPtr status);
    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint session);
    public static int Close(string file) {
        uint session;
        int error = RmStartSession(out session, 0, new System.Text.StringBuilder(64));
        if (error != 0) return error;
        error = RmRegisterResources(session, 1, new[] { file }, 0, System.IntPtr.Zero, 0, null);
        if (error == 0) error = RmShutdown(session, 1, System.IntPtr.Zero);
        RmEndSession(session);
        return error;
    }
"@

# Closes the app at several moments after its start, when different things are under way.
function Test-Closing {
    foreach ($case in @(0, $false), @(300, $true), @(700, $false), @(1200, $true), @(2000, $false), @(3000, $true), @(3000, $true), @(4500, $false), @(6500, $true)) {
        $age, $plain = $case
        Start-App @() -Age $age -Plain:$plain
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $answer = [QuickProtect.RestartManager]::Close($exe)
        $seconds = $clock.Elapsed.TotalSeconds
        # The Restart Manager only kills an app after half a minute.
        $itself = if ($plain) { $seconds -lt 25 } else { (Get-Content $output -Raw) -match '\[Quit\] cleaned up' }
        Check ("closed {0} ms after it was up{1}: {2:n1} s, answer {3}, by itself: {4}" -f $age, $(if ($plain) { " (plain start)" }), $seconds, $answer, $itself) `
            ($answer -eq 0 -and $itself -and $seconds -lt 15 -and (Get-App).Count -eq 0)
    }
}

function Invoke-Uninstall([string]$name) {
    Set-ItemProperty $run QuickProtect "`"$exe`"" # "Start at login"
    Invoke-Timed $name (Join-Path $app "unins000.exe")
    # Its last act, removing itself, comes just after it ends.
    Check "the install folder is gone" (Wait-Until { -not (Test-Path $app) } 10)
    if (Test-Path $app) { Get-ChildItem $app -Recurse -Force | Select-Object -First 20 | ForEach-Object { Write-Host "    left: $($_.FullName)" } }
    Check "the app has ended" ((Get-App).Count -eq 0)
    Check "the notification pictures are gone" (-not (Test-Path $alerts))
    foreach ($key in $keys) { Check "$(Split-Path -Leaf $key) is gone from the registry" (-not (Test-Path $key)) }
    Check "start at login is gone" ($null -eq (Get-ItemProperty $run -Name QuickProtect -ErrorAction SilentlyContinue))
}

function Invoke-Update([string]$name) {
    Invoke-Timed $name $setup.FullName
    Check "the app is installed" (Test-Path $exe)
}

$other = $null
try {
    New-Item -ItemType Directory (Join-Path $work "other") | Out-Null
    $namesake = Join-Path $work "other\QuickProtect.exe"
    Copy-Item "$env:SystemRoot\System32\PING.EXE" $namesake
    $other = Start-Process $namesake -ArgumentList "-t", "127.0.0.1" -PassThru -WindowStyle Hidden

    foreach ($state in @(@("tray", @()), @("panel", @("--open-panel")))) {
        Write-Host "Update, then uninstall, while the app runs ($($state[0]))"
        Invoke-Update "install-$($state[0])"
        Start-App $state[1]
        Invoke-Update "update-$($state[0])"
        Start-App $state[1]
        Check "the app lets Windows sign out" ((Request-SignOut) -eq "yes")
        Check "and ends" (Wait-Until { (Get-App).Count -eq 0 } 15)
        Start-App $state[1]
        Invoke-Uninstall "uninstall-$($state[0])"
    }
    Check "another program of the same name still runs" (-not $other.HasExited)

    if ($Released) {
        foreach ($state in @(@("tray", @()), @("panel", @("--open-panel")))) {
            Write-Host "Update the released version while it runs ($($state[0]))"
            Invoke-Timed "released-$($state[0])" $Released
            Start-App $state[1] -Older
            # Only for the record: a released version can't be changed any more.
            if ((Request-SignOut) -eq "yes") {
                $ended = Wait-Until { (Get-App).Count -eq 0 } 15
                Write-Host "  and then it ended: $ended"
                # Started a second time while it runs, it would open its panel.
                if ($ended) { Start-App $state[1] -Older }
            }
            Invoke-Timed "update-released-$($state[0])" $setup.FullName -Older
            Start-App $state[1] # the new one
            Invoke-Uninstall "uninstall-updated-$($state[0])"
        }
    }

    Write-Host "Close the app at different moments, then uninstall when it isn't running"
    Invoke-Update "install-idle"
    Test-Closing
    Invoke-Uninstall "uninstall-idle"

    Write-Host "Uninstall while another copy starts at login"
    Invoke-Update "install-beside"
    Set-ItemProperty $run QuickProtect "`"$namesake`""
    Invoke-Timed "uninstall-beside" (Join-Path $app "unins000.exe")
    Check "its start at login stays" ((Get-ItemProperty $run).QuickProtect -eq "`"$namesake`"")
}
finally {
    if ($other -and -not $other.HasExited) { $other.Kill() }
    Get-App | Stop-Process -Force
    $crash = Join-Path $config "crash.log"
    if (Test-Path $crash) {
        # It may even have ended in time by crashing.
        Check "the app never crashed" $false
        Get-Content $crash
    }
    # None of these was here before (checked above).
    $left = Join-Path $app "unins000.exe"
    if (Test-Path $left) { Start-Process $left -ArgumentList "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" -Wait }
    Remove-ItemProperty $run -Name QuickProtect -ErrorAction SilentlyContinue
    Remove-Item $config, $data, $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures) { Write-Host "::error::Windows installer: $($failures -join '; ')"; exit 1 }
Write-Host "All installer checks passed."
