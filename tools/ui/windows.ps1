# Helpers for driving Badlook on Windows, like tools/ui/ui.sh on Linux. Dot-source: . tools\ui\windows.ps1
# Controls are found by their accessible name (Windows UI Automation) and used in the background:
#   Start-Badlook -DataDir D [-TrustedCert C] [-Exe E]   run the built app on a test profile
#   Wait-Badlook                       wait for its main window
#   Close-Badlook                      close it like the window's close button and wait for it to exit
#   Save-BadlookShot NAME              capture the window to screenshots\ui\NAME.png (prints the path)
#   Invoke-BadlookControl NAME [-Type Button]   press a button, select a list row, ...
#   Set-BadlookText NAME TEXT          set a text field (To, Cc, Bcc, Subject, ...)
#   Get-BadlookText NAME               read a text field
#   Get-BadlookControls                list named controls (name, type, window-relative bounds)
# The compose body is a WebView2 page that only takes real input. These bring Badlook to the front
# and stop with an error if it doesn't stay there, so input never lands in another window:
#   Click-Badlook X Y                  click at window-relative pixels (as in Save-BadlookShot)
#   Send-BadlookText TEXT              type into what has focus
#   Send-BadlookKey KEY [-Ctrl] [-Shift]   Return, Tab, Escape, Backspace, Delete, Home, End, Left, ...
# Alt is never sent: some keyboard remappers turn a synthesized Alt into the Windows key.
# Never point these at real accounts; see tools/testmail.

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
if (-not ('BadlookUi' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System; using System.Drawing; using System.Drawing.Imaging; using System.Runtime.InteropServices; using System.Threading;
public static class BadlookUi {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort Vk; public ushort Scan; public uint Flags; public uint Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int Dx, Dy; public uint Data, Flags, Time; public IntPtr Extra; }
    [StructLayout(LayoutKind.Explicit)] struct UNION { [FieldOffset(0)] public KEYBDINPUT K; [FieldOffset(0)] public MOUSEINPUT M; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint Type; public UNION U; }
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    // Physical pixels everywhere, so screenshots, window bounds and clicks agree on scaled displays
    static BadlookUi() { SetProcessDpiAwarenessContext(new IntPtr(-4)); }

    public static void Init() { }

    public static bool IsFront(IntPtr h) { return GetForegroundWindow() == h; }

    public static bool Front(IntPtr h) {
        if (IsIconic(h)) ShowWindow(h, 9);
        uint pid; uint me = GetCurrentThreadId();
        uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out pid);
        uint target = GetWindowThreadProcessId(h, out pid);
        AttachThreadInput(me, fg, true); AttachThreadInput(me, target, true);
        BringWindowToTop(h); SetForegroundWindow(h);
        AttachThreadInput(me, target, false); AttachThreadInput(me, fg, false);
        if (!IsFront(h)) { ShowWindow(h, 6); ShowWindow(h, 9); SetForegroundWindow(h); }
        Thread.Sleep(150);
        return IsFront(h);
    }

    public static void Capture(IntPtr h, string path) {
        RECT r; GetWindowRect(h, out r);
        using (var bitmap = new Bitmap(r.R - r.L, r.B - r.T))
        using (var g = Graphics.FromImage(bitmap)) {
            var hdc = g.GetHdc();
            PrintWindow(h, hdc, 2); // PW_RENDERFULLCONTENT: includes the WebView2 editor
            g.ReleaseHdc(hdc);
            bitmap.Save(path, ImageFormat.Png);
        }
    }

    static INPUT Key(ushort vk, ushort scan, uint flags) { var i = new INPUT(); i.Type = 1; i.U.K.Vk = vk; i.U.K.Scan = scan; i.U.K.Flags = flags; return i; }
    public static void Vk(ushort vk, bool up) { SendInput(1, new[] { Key(vk, 0, up ? 2u : 0u) }, Marshal.SizeOf(typeof(INPUT))); }
    public static void Unicode(IntPtr h, string text) {
        foreach (var ch in text) {
            if (!IsFront(h)) throw new InvalidOperationException("Badlook lost the front; stopped typing.");
            SendInput(2, new[] { Key(0, ch, 4), Key(0, ch, 6) }, Marshal.SizeOf(typeof(INPUT)));
            Thread.Sleep(15);
        }
    }
    public static void Click(int x, int y) {
        SetCursorPos(x, y); Thread.Sleep(60);
        var down = new INPUT(); down.Type = 0; down.U.M.Flags = 2;
        var up = new INPUT(); up.Type = 0; up.U.M.Flags = 4;
        SendInput(2, new[] { down, up }, Marshal.SizeOf(typeof(INPUT)));
    }
}
'@
}

[BadlookUi]::Init() # before any UI Automation call, so all of it is in physical pixels
$script:BadlookRepo = (Resolve-Path "$PSScriptRoot\..\..").Path
$script:BadlookShots = Join-Path $BadlookRepo 'screenshots\ui'
$script:AE = [Windows.Automation.AutomationElement]
$script:TS = [Windows.Automation.TreeScope]

function Start-Badlook {
    param(
        [Parameter(Mandatory)][string]$DataDir,
        [string]$TrustedCert,
        [string]$Exe = (Join-Path $BadlookRepo 'src\Badlook.UI\bin\Debug\net10.0\Badlook.UI.exe'),
        [string]$Log)
    if (-not (Test-Path $Exe)) { throw "Build Badlook first: $Exe" }
    $env:BADLOOK_DATA_DIR = $DataDir
    if ($TrustedCert) { $env:BADLOOK_DEV_TRUSTED_CERT = $TrustedCert }
    $arguments = @{ FilePath = $Exe; WorkingDirectory = $BadlookRepo; PassThru = $true }
    if ($Log) { $arguments.RedirectStandardOutput = $Log }
    Start-Process @arguments
}

function Get-BadlookProcess { Get-Process Badlook.UI -ErrorAction SilentlyContinue | Select-Object -First 1 }

function Get-BadlookWindow {
    $process = Get-BadlookProcess
    if (-not $process) { throw 'Badlook is not running' }
    $condition = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($AE::ProcessIdProperty, $process.Id),
        [Windows.Automation.PropertyCondition]::new($AE::ControlTypeProperty, [Windows.Automation.ControlType]::Window))
    $AE::RootElement.FindAll($TS::Children, $condition) | Where-Object { $_.Current.Name -eq 'Badlook' } | Select-Object -First 1
}

function Wait-BadlookCondition([scriptblock]$Condition, [string]$What, [int]$Seconds = 30) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try { $value = & $Condition; if ($value) { return $value } } catch { }
        Start-Sleep -Milliseconds 200
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timed out waiting for $What"
}

function Wait-Badlook([int]$Seconds = 60) {
    $window = Wait-BadlookCondition { Get-BadlookWindow } 'the Badlook window' $Seconds
    Start-Sleep -Seconds 2
    $window
}

function Close-Badlook([int]$Seconds = 30) {
    # Like the window's close button: open drafts are saved before it exits
    (Get-BadlookWindow).GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    Wait-BadlookCondition { -not (Get-BadlookProcess) } 'Badlook to exit' $Seconds | Out-Null
}

function Get-BadlookHandle { [IntPtr](Get-BadlookWindow).Current.NativeWindowHandle }

function Save-BadlookShot([Parameter(Mandatory)][string]$Name) {
    New-Item -ItemType Directory -Force $BadlookShots | Out-Null
    $path = Join-Path $BadlookShots "$Name.png"
    [BadlookUi]::Capture((Get-BadlookHandle), $path)
    $path
}

function Find-BadlookControl([string]$Name, [string]$Type) {
    $conditions = @([Windows.Automation.PropertyCondition]::new($AE::NameProperty, $Name))
    if ($Type) {
        $conditions += [Windows.Automation.PropertyCondition]::new($AE::ControlTypeProperty, [Windows.Automation.ControlType]::$Type)
    }
    $condition = if ($conditions.Count -eq 1) { $conditions[0] } else { [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]]$conditions) }
    (Get-BadlookWindow).FindAll($TS::Descendants, $condition) |
        Where-Object { -not $_.Current.IsOffscreen } | Select-Object -First 1
}

function Wait-BadlookControl([string]$Name, [string]$Type, [int]$Seconds = 15) {
    Wait-BadlookCondition { Find-BadlookControl $Name $Type } "'$Name'" $Seconds
}

function Invoke-BadlookControl([Parameter(Mandatory)][string]$Name, [string]$Type) {
    $control = Wait-BadlookControl $Name $Type
    foreach ($kind in 'Invoke', 'SelectionItem', 'Toggle', 'ExpandCollapse') {
        $patternType = "System.Windows.Automation.${kind}Pattern" -as [type]
        $pattern = $null
        if ($control.TryGetCurrentPattern($patternType::Pattern, [ref]$pattern)) {
            switch ($kind) {
                'Invoke' { $pattern.Invoke() }
                'SelectionItem' { $pattern.Select() }
                'Toggle' { $pattern.Toggle() }
                'ExpandCollapse' { $pattern.Expand() }
            }
            return
        }
    }
    throw "'$Name' can't be pressed"
}

function Set-BadlookText([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][AllowEmptyString()][string]$Text) {
    $field = Wait-BadlookControl $Name 'Edit'
    $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Text)
}

function Get-BadlookText([Parameter(Mandatory)][string]$Name) {
    (Wait-BadlookControl $Name 'Edit').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
}

function Get-BadlookControls {
    $window = Get-BadlookWindow
    $origin = $window.Current.BoundingRectangle
    $window.FindAll($TS::Descendants, [Windows.Automation.Condition]::TrueCondition) |
        Where-Object { $_.Current.Name -and -not $_.Current.IsOffscreen -and -not $_.Current.BoundingRectangle.IsEmpty } |
        ForEach-Object {
            $bounds = $_.Current.BoundingRectangle
            [pscustomobject]@{
                Name = $_.Current.Name
                Type = $_.Current.ControlType.ProgrammaticName -replace '^ControlType\.'
                X = [int]($bounds.X - $origin.X); Y = [int]($bounds.Y - $origin.Y)
                Width = [int]$bounds.Width; Height = [int]$bounds.Height
            }
        }
}

function Enter-BadlookFront {
    $handle = Get-BadlookHandle
    if (-not [BadlookUi]::Front($handle)) { throw 'Could not bring Badlook to the front; nothing was sent.' }
    $handle
}

function Click-Badlook([int]$X, [int]$Y) {
    $handle = Enter-BadlookFront
    $rect = New-Object BadlookUi+RECT
    [void][BadlookUi]::GetWindowRect($handle, [ref]$rect)
    [BadlookUi]::Click($rect.L + $X, $rect.T + $Y)
    Start-Sleep -Milliseconds 300
}

function Send-BadlookText([Parameter(Mandatory)][string]$Text) {
    $handle = Enter-BadlookFront
    [BadlookUi]::Unicode($handle, $Text)
}

function Send-BadlookKey([Parameter(Mandatory)][string]$Key, [switch]$Ctrl, [switch]$Shift) {
    $keys = @{ Return = 0x0D; Enter = 0x0D; Tab = 0x09; Escape = 0x1B; Backspace = 0x08; Delete = 0x2E
               Home = 0x24; End = 0x23; Left = 0x25; Up = 0x26; Right = 0x27; Down = 0x28; Space = 0x20 }
    $vk = if ($keys.ContainsKey($Key)) { $keys[$Key] } elseif ($Key -match '^[A-Za-z0-9]$') { [int][char]$Key.ToUpperInvariant() } else { throw "Unknown key '$Key' (Alt is never sent)" }
    $handle = Enter-BadlookFront
    $modifiers = @(); if ($Ctrl) { $modifiers += 0x11 }; if ($Shift) { $modifiers += 0x10 }
    foreach ($m in $modifiers) { [BadlookUi]::Vk($m, $false) }
    [BadlookUi]::Vk($vk, $false); [BadlookUi]::Vk($vk, $true)
    foreach ($m in $modifiers) { [BadlookUi]::Vk($m, $true) }
    if (-not [BadlookUi]::IsFront($handle)) { Write-Warning 'Badlook was no longer in front after the key' }
    Start-Sleep -Milliseconds 200
}
