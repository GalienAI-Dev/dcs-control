#Requires -Version 7
# Test of ramsnap.ps1: the table from a made-up address space (any system), then on Windows this very process, with memory
# of known size and kind, read from outside, and the whole script in the PowerShell that Windows has. No DCS.
#   pwsh -NoProfile -File tools\ram\test_ramsnap.ps1
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'ramsnap.ps1'
. $script -Library
$fails = 0
function Check([string]$what, [bool]$ok, [string]$detail = '') { if ($ok) { Write-Host "PASS $what" } else { Write-Host "FAIL $what $detail"; $script:fails++ } }
$dir = Join-Path ([IO.Path]::GetTempPath()) ("ramsnap-test-" + [guid]::NewGuid().ToString('n').Substring(0, 8))
New-Item -ItemType Directory $dir | Out-Null

$COMMIT = 0x1000; $RESERVE = 0x2000; $PRIVATE = 0x20000; $MAPPED = 0x40000; $IMAGE = 0x1000000; $RW = 4; $WC = 0x404
$all = [Collections.Generic.List[DcsRam.Region]]::new()
$next = [uint64]0x10000
function Add-Region([uint64]$Kb, $State, $Type, $Protect = $RW, [uint64]$RamKb = 0, [string]$File, [switch]$SameBlock) {
  $r = [DcsRam.Region]::new()
  if (-not $SameBlock) { $script:block = $script:next }
  $r.Block = $script:block; $r.Base = $script:next; $r.Size = $Kb * 1KB; $r.State = $State; $r.Type = $Type; $r.Protect = $Protect; $r.InRam = $RamKb * 1KB
  if ($File) { $r.File = $File }
  $script:next += $r.Size; $all.Add($r)
}
Add-Region 64 $COMMIT $PRIVATE -RamKb 64                                     # small
Add-Region 1024 $COMMIT $PRIVATE -RamKb 512                                  # a block of 16 MB, 1 MB of it in use: medium
Add-Region (15 * 1024) $RESERVE $PRIVATE -SameBlock
Add-Region (32 * 1024) $COMMIT $PRIVATE -RamKb 1024                          # large
Add-Region (64 * 1024) $COMMIT $PRIVATE $WC                                  # two of what the driver may keep for the card
Add-Region (64 * 1024) $COMMIT $PRIVATE $WC -RamKb 4
Add-Region (100 * 1024) $COMMIT $MAPPED -RamKb 2048 -File '\Device\HarddiskVolume3\Users\somebody\maps\terrain.bin'
Add-Region 256 $COMMIT $MAPPED -RamKb 256                                    # no file behind it
Add-Region 512 $COMMIT $IMAGE -RamKb 128 -File '\Device\HarddiskVolume3\bin\engine.dll'
Add-Region 4096 $RESERVE $PRIVATE                                            # only reserved: nowhere in the table

$k = [DcsRam.Reader]::Sum($all)
$is = { param($i, $mb, $ramKb, $blocks) $k[$i].Promised -eq $mb * 1MB -and $k[$i].InRam -eq $ramKb * 1KB -and $k[$i].Blocks -eq $blocks }
Check 'private blocks go by the size of the whole block, reserved part included' ((& $is 0 0.0625 64 1) -and (& $is 1 1 512 1) -and (& $is 2 32 1024 1))
Check 'write-combined memory is a kind of its own' (& $is 3 128 4 2)
Check 'files, shared memory without one, and programs are apart' ((& $is 4 100 2048 1) -and (& $is 5 0.25 256 1) -and (& $is 6 0.5 128 1))
$s = [DcsRam.Reader]::Sizes($all, 2)
Check 'sizes: the largest first, no more than asked' ($s.Count -eq 2 -and $s[0].Name -eq '65536 KB, write-combined' -and $s[0].Blocks -eq 2 -and $s[1].Name -eq '32768 KB')
$f = [DcsRam.Reader]::Files($all, 5)
Check 'files: the folder and the name, never the whole path' ($f.Count -eq 1 -and $f[0].Name -eq 'maps\terrain.bin') "$($f.Name)"

# The report, and the change since the reading before.
$one = [pscustomobject]@{
  format = 'ramsnap/1'; time = '2026-12-28T20:00:00'; label = 'menu'; program = 'DCS'; id = 7; started = '2026-12-28T19:00:00'; seconds = 1.5
  promised = 1000; promisedPeak = 1200; inRam = 400; inRamPeak = 500; notVisible = 839
  pc = [pscustomobject]@{ ram = 64000; ramFree = 30000; promised = 40000; promiseLimit = 70000 }; card = $null
  kinds = @($k | ForEach-Object { ConvertTo-Row $_ $true }); sizes = @($s | ForEach-Object { ConvertTo-Row $_ $true }); files = @()
}
$two = ($one | ConvertTo-Json -Depth 5 | ConvertFrom-Json); $two.label = 'flight'; $two.kinds[3].promised = 1128; $two.notVisible = 800
$file = Join-Path $dir 'r.jsonl'
Check 'no file yet: nothing before' ($null -eq (Get-Before $file $one))
$other = ($one | ConvertTo-Json -Depth 5 | ConvertFrom-Json); $other.started = '2026-12-27T19:00:00'; $other.label = 'yesterday'
[IO.File]::WriteAllText($file, "not json`n" + (@($one, $other) | ForEach-Object { ($_ | ConvertTo-Json -Depth 5 -Compress) + "`n" } | Join-String))
$before = Get-Before $file $two
Check 'the reading before is of the same run of the program' ($before.label -eq 'menu') "$($before.label)"
$text = (Format-Reading $two $before) -join "`n"
Check 'the change of each kind' ($text -match 'write-combined +1,128 +0 +2 +\+1,000' -and $text -match 'not visible +800 +-39' -and $text -match 'graphics cards: n/a') $text
Check 'the first reading has no change' (((Format-Reading $one $null) -join "`n") -notmatch 'change')

# Windows PowerShell 5.1 compiles C# 5.
$code = [regex]::Match([IO.File]::ReadAllText($script), "(?s)TypeDefinition @'\r?\n(.*?)\r?\n'@").Groups[1].Value
$old = $true; try { Add-Type -TypeDefinition $code.Replace('namespace DcsRam', 'namespace DcsRam5') -CompilerOptions '/langversion:5' -OutputAssembly (Join-Path $dir 'five.dll') } catch { $old = $false; $why = "$_" }
Check 'the C# is what the old compiler knows' $old $why

if ($IsWindows) {
  Add-Type -Namespace Test -Name Mem -MemberDefinition @'
[DllImport("kernel32.dll")] public static extern IntPtr VirtualAlloc(IntPtr at, UIntPtr size, uint type, uint protect);
[DllImport("kernel32.dll")] public static extern bool VirtualFree(IntPtr at, UIntPtr size, uint type);
'@
  $read = { $h = [DcsRam.Reader]::Open($PID); try { [DcsRam.Reader]::ReadTotals($h); , [DcsRam.Reader]::Walk($h, $true) } finally { [DcsRam.Reader]::Close($h) } }
  $t0 = (& $read)[0]
  $wc = [Test.Mem]::VirtualAlloc(0, [UIntPtr]::new(64MB), 0x3000, $WC)
  $rw = [Test.Mem]::VirtualAlloc(0, [UIntPtr]::new(48MB), 0x3000, $RW)
  for ($i = 0; $i -lt 24MB; $i += 4096) { [Runtime.InteropServices.Marshal]::WriteByte([IntPtr]($rw.ToInt64() + $i), 1) }  # half of it
  $bin = Join-Path $dir 'terrain.bin'; [IO.File]::WriteAllBytes($bin, [byte[]]::new(8MB))
  $map = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateFromFile($bin); $view = $map.CreateViewAccessor()
  for ($i = 0; $i -lt 8MB; $i += 4096) { [void]$view.ReadByte($i) }
  $t1, $w1 = & $read
  $block = { param($at) $b = [Collections.Generic.List[DcsRam.Region]]::new(); foreach ($r in $w1) { if ($r.Block -eq $at.ToInt64()) { $b.Add($r) } }; , $b }
  $k = [DcsRam.Reader]::Sum((& $block $wc))
  Check 'untouched write-combined memory: promised, not in RAM' ($k[3].Promised -eq 64MB -and $k[3].InRam -eq 0) "$($k[3].Promised / 1MB) $($k[3].InRam / 1MB)"
  $k = [DcsRam.Reader]::Sum((& $block $rw))
  Check 'half touched memory: 48 MB promised, 24 in RAM' ($k[2].Promised -eq 48MB -and $k[2].InRam -eq 24MB) "$($k[2].Promised / 1MB) $($k[2].InRam / 1MB)"
  $mine = [DcsRam.Reader]::Files($w1, 1000) | Where-Object Name -like '*\terrain.bin'
  Check 'a file read as memory, by name' ($mine.Promised -eq 8MB -and $mine.InRam -eq 8MB) "$($mine.Promised) $($mine.InRam)"
  Check 'Windows'' own total grows with it' (($t1.Promised - $t0.Promised) -ge 112MB) "$(($t1.Promised - $t0.Promised) / 1MB)"
  $view.Dispose(); $map.Dispose()
  [void][Test.Mem]::VirtualFree($wc, [UIntPtr]::Zero, 0x8000); [void][Test.Mem]::VirtualFree($rw, [UIntPtr]::Zero, 0x8000)

  $shell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
  if (Test-Path $shell) {
    $out = Join-Path $dir 'five.jsonl'
    $said = & $shell -NoProfile -ExecutionPolicy Bypass -File $script -Id $PID -Label test -Out $out -Every 1 -Times 2 2>&1 | Out-String
    $rows = @(if (Test-Path $out) { [IO.File]::ReadAllLines($out) | ConvertFrom-Json })
    Check 'the whole script in Windows PowerShell' ($LASTEXITCODE -eq 0 -and $rows.Count -eq 2 -and $rows[1].promised -gt 0 -and $said -match 'write-combined') $said
  } else { Write-Host 'SKIP the whole script in Windows PowerShell: not on this PC' }
} else { Write-Host 'SKIP reading a real process: Windows only' }
Remove-Item -Recurse -Force $dir
if ($fails) { Write-Host "$fails check(s) failed"; exit 1 }
Write-Host 'all checks passed'
