# Temporary: what is the app doing while it doesn't end?
$ErrorActionPreference = "Continue"
$exe = (Resolve-Path (Join-Path $PSScriptRoot "..\dist\win-x64\QuickProtect.exe")).Path
$config = Join-Path $env:APPDATA "QuickProtect"
New-Item -ItemType Directory $config -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $config "preferences.json"), '{"unifi.ipAddress":"127.0.0.1:9","unifi.hasCompletedOnboarding":true,"unifi.autoStartPromptShown":true,"unifi.alertModes":{"cam1":"notification"}}')
$cdb = "C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\cdb.exe"
Write-Host "cdb: $(Test-Path $cdb)"
$code = @"
using System; using System.Runtime.InteropServices; using System.Text;
public static class W {
  delegate bool E(IntPtr w, IntPtr s);
  [DllImport("user32.dll")] static extern bool EnumWindows(E e, IntPtr s);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out int p);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr w, StringBuilder n, int s);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
  [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr w);
  public static void List(int pid) { EnumWindows((w,s)=>{ int p; var t=GetWindowThreadProcessId(w,out p); if(p==pid){ var n=new StringBuilder(256); GetClassName(w,n,256); Console.WriteLine("    window "+w+" thread "+t+" visible "+IsWindowVisible(w)+" hung "+IsHungAppWindow(w)+" "+n);} return true;}, IntPtr.Zero); }
  [DllImport("rstrtmgr.dll", CharSet=CharSet.Unicode)] static extern int RmStartSession(out uint s, int f, StringBuilder k);
  [DllImport("rstrtmgr.dll", CharSet=CharSet.Unicode)] static extern int RmRegisterResources(uint s, uint n, string[] f, uint a, IntPtr x, uint c, string[] v);
  [DllImport("rstrtmgr.dll")] static extern int RmShutdown(uint s, uint f, IntPtr p);
  [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint s);
  public static System.Threading.Tasks.Task<int> Close(string file) { return System.Threading.Tasks.Task.Run(()=>{ uint s; int e=RmStartSession(out s,0,new StringBuilder(64)); if(e!=0) return e; e=RmRegisterResources(s,1,new[]{file},0,IntPtr.Zero,0,null); if(e==0) e=RmShutdown(s,1,IntPtr.Zero); RmEndSession(s); return e; }); }
}
"@
Add-Type -TypeDefinition $code
foreach ($age in 0, 300, 1200, 3000, 300, 700, 2000, 5000, 1500, 1500, 3000, 6500) {
    $out = Join-Path $env:RUNNER_TEMP ("d" + [Guid]::NewGuid().ToString("N"))
    $p = Start-Process $exe -RedirectStandardOutput $out -PassThru
    $null = $p.Handle
    Start-Sleep -Milliseconds (1500 + $age)
    Write-Host "=== $age ms, pid $($p.Id)"
    [W]::List($p.Id)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $close = [W]::Close($exe)
    if (-not $p.WaitForExit(4000)) {
        Write-Host "--- still there after 4 s; output:"; Get-Content $out | ForEach-Object { Write-Host "    $_" }
        [W]::List($p.Id)
        if (Test-Path $cdb) { & $cdb -pv -p $p.Id -c ".symfix; .reload; ~*kc 40; q" 2>&1 | Select-Object -First 400 | ForEach-Object { Write-Host "    $_" } }
        $null = $p.WaitForExit(45000)
    }
    Write-Host "=== ended after $($clock.Elapsed.TotalSeconds) s, exit code $($p.ExitCode), RM $($close.Result)"
    Get-Content $out -Tail 6 | ForEach-Object { Write-Host "    $_" }
}
Remove-Item $config -Recurse -Force
Remove-Item (Join-Path $env:LOCALAPPDATA "QuickProtect") -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item "HKCU:\Software\Classes\AppUserModelId\QuickProtect.Alerts", "HKCU:\Software\Classes\quickprotect-alert" -Recurse -Force -ErrorAction SilentlyContinue
