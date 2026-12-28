<#
  What a program's memory is made of, read from outside while it runs. Read only: it opens the program for questions
  alone (PROCESS_QUERY_INFORMATION), reads none of its bytes, changes and loads nothing. Runs in the PowerShell that
  Windows has (5.1) and in 7, with nothing to build.

    powershell -ExecutionPolicy Bypass -File ramsnap.ps1 [-Name DCS] [-Label menu] [-Every 120 -Times 20]

  "promised" (commit) is what Windows has to find room for, in RAM or in the page file: the "private" figure of
  dcsqvcull.log, and no RAM until it is used. "in RAM" is what is there now. The two can lie many GB apart: a program
  may ask for more than it touches, and Windows can keep room for a copy of what lies on the graphics card. So the
  table has both, by what the memory is:
    engine blocks    private memory, by the size of the block it belongs to
    write-combined   private memory the processor only writes to: as a rule room for the graphics card's things
    not visible      promised to the program, but in no block of its address space
    files            files it reads as memory. They cost no promise, and Windows takes their RAM back when it is short
    shared, no file  memory it can share with others. Promised too, but Windows does not count it as the program's
  -Label names the moment. Each reading is one JSON line at the end of -Out (default: ramsnap.jsonl in the temp folder);
  the last column is the change since the reading before it of the same run of the program.
  -Every N -Times M: a reading every N seconds, until M are done or the program ends.
  -NoRam leaves "in RAM" out by kind. Asking for it takes a second or more with tens of GB, and may make a flight hitch.
  Exit 0 fine, 1 the program is not running or does not let itself be asked. Test: test_ramsnap.ps1.
#>
param(
  [string]$Name = 'DCS', [int]$Id, [string]$Label = '', [string]$Out = (Join-Path ([IO.Path]::GetTempPath()) 'ramsnap.jsonl'),
  [int]$Every = 60, [int]$Times = 1, [switch]$NoRam, [switch]$Library
)
$ErrorActionPreference = 'Stop'

# C# 5 only: that is what the compiler of Windows PowerShell 5.1 knows.
if (-not ('DcsRam.Reader' -as [type])) {
  Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DcsRam {
  public class Region {
    public ulong Block, Base, Size, InRam;  // Block: the start of the allocation it belongs to
    public uint State, Protect, Type;
    public string File;
  }
  public class Kind {
    public string Name;
    public ulong Promised, InRam;
    public int Blocks;
  }
  public class Totals {
    public ulong Promised, PeakPromised, InRam, PeakInRam;
    public ulong PcRam, PcRamFree, PcPromised, PcPromiseLimit;
  }

  public static class Reader {
    const uint Commit = 0x1000, Reserve = 0x2000, Free = 0x10000;
    const uint Private = 0x20000, Mapped = 0x40000, Image = 0x1000000;
    const uint WriteCombine = 0x400;
    const ulong MB = 1048576;

    [StructLayout(LayoutKind.Sequential)]
    struct BasicInfo {
      public UIntPtr BaseAddress, AllocationBase;
      public uint AllocationProtect, Pad1;
      public UIntPtr RegionSize;
      public uint State, Protect, Type, Pad2;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Counters {
      public uint Size, PageFaults;
      public UIntPtr PeakWorkingSet, WorkingSet, A, B, C, D, Pagefile, PeakPagefile, PrivateUsage;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PcInfo {
      public uint Size;
      public UIntPtr CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache;
      public UIntPtr KernelTotal, KernelPaged, KernelNonpaged, PageSize;
      public uint Handles, Processes, Threads;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern UIntPtr VirtualQueryEx(IntPtr h, UIntPtr at, out BasicInfo info, UIntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool K32QueryWorkingSetEx(IntPtr h, [In, Out] ulong[] pages, uint bytes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint K32GetMappedFileNameW(IntPtr h, UIntPtr at, StringBuilder name, uint chars);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool K32GetProcessMemoryInfo(IntPtr h, ref Counters c, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool K32GetPerformanceInfo(ref PcInfo info, uint size);

    public static IntPtr Open(int id) {
      IntPtr h = OpenProcess(0x400, false, id);  // PROCESS_QUERY_INFORMATION
      if (h == IntPtr.Zero) throw new Win32Exception();
      return h;
    }
    public static void Close(IntPtr h) { CloseHandle(h); }

    public static Totals ReadTotals(IntPtr h) {
      Counters c = new Counters();
      c.Size = (uint)Marshal.SizeOf(typeof(Counters));
      if (!K32GetProcessMemoryInfo(h, ref c, c.Size)) throw new Win32Exception();
      PcInfo p = new PcInfo();
      p.Size = (uint)Marshal.SizeOf(typeof(PcInfo));
      if (!K32GetPerformanceInfo(ref p, p.Size)) throw new Win32Exception();
      ulong page = p.PageSize.ToUInt64();
      Totals t = new Totals();
      t.Promised = c.PrivateUsage.ToUInt64();
      t.PeakPromised = c.PeakPagefile.ToUInt64();
      t.InRam = c.WorkingSet.ToUInt64();
      t.PeakInRam = c.PeakWorkingSet.ToUInt64();
      t.PcRam = p.PhysicalTotal.ToUInt64() * page;
      t.PcRamFree = p.PhysicalAvailable.ToUInt64() * page;
      t.PcPromised = p.CommitTotal.ToUInt64() * page;
      t.PcPromiseLimit = p.CommitLimit.ToUInt64() * page;
      return t;
    }

    // Every region that is in use or reserved, lowest address first.
    public static List<Region> Walk(IntPtr h, bool ram) {
      List<Region> all = new List<Region>();
      UIntPtr size = new UIntPtr((uint)Marshal.SizeOf(typeof(BasicInfo)));
      ulong[] pages = ram ? new ulong[2 * 4096] : null;
      StringBuilder name = new StringBuilder(1024);
      ulong at = 0, fileBlock = 0;
      string file = null;
      BasicInfo i;
      while (VirtualQueryEx(h, new UIntPtr(at), out i, size) != UIntPtr.Zero) {
        ulong start = i.BaseAddress.ToUInt64(), bytes = i.RegionSize.ToUInt64();
        if (bytes == 0 || start + bytes <= at) break;
        at = start + bytes;
        if (i.State == Free) continue;
        Region r = new Region();
        r.Block = i.AllocationBase.ToUInt64();
        r.Base = start;
        r.Size = bytes;
        r.State = i.State;
        r.Protect = i.Protect;
        r.Type = i.Type;
        if (i.Type != Private) {
          if (r.Block != fileBlock) {
            name.Length = 0;
            file = K32GetMappedFileNameW(h, new UIntPtr(start), name, 1024) > 0 ? name.ToString() : null;
            fileBlock = r.Block;
          }
          r.File = file;
        }
        if (ram && i.State == Commit) r.InRam = CountInRam(h, start, bytes, pages);
        all.Add(r);
      }
      return all;
    }

    // Pages in the working set, 16 MB a question: Windows holds the program's memory lock only that long at a time.
    static ulong CountInRam(IntPtr h, ulong start, ulong bytes, ulong[] pages) {
      ulong found = 0, left = bytes / 4096, at = start;
      while (left > 0) {
        int n = (int)Math.Min(left, (ulong)(pages.Length / 2));
        for (int k = 0; k < n; k++) { pages[2 * k] = at + (ulong)k * 4096; pages[2 * k + 1] = 0; }
        if (K32QueryWorkingSetEx(h, pages, (uint)(n * 16)))
          for (int k = 0; k < n; k++) found += pages[2 * k + 1] & 1;
        at += (ulong)n * 4096;
        left -= (ulong)n;
      }
      return found * 4096;
    }

    // The table: the kinds in a fixed order, whether there is any of one or not.
    public static Kind[] Sum(List<Region> all) {
      string[] names = { "engine blocks under 1 MB", "engine blocks of 1 to 16 MB", "engine blocks over 16 MB",
                         "write-combined", "files", "shared, no file", "programs and DLLs" };
      Kind[] kinds = new Kind[names.Length];
      for (int k = 0; k < names.Length; k++) { kinds[k] = new Kind(); kinds[k].Name = names[k]; }
      foreach (KeyValuePair<ulong, List<Region>> b in ByBlock(all)) {
        ulong span = Span(b.Value);
        int own = span < MB ? 0 : span <= 16 * MB ? 1 : 2;
        bool[] seen = new bool[names.Length];
        foreach (Region r in b.Value) {
          if (r.State != Commit) continue;
          int k = r.Type == Image ? 6 : r.Type == Mapped ? (r.File != null ? 4 : 5) : (r.Protect & WriteCombine) != 0 ? 3 : own;
          kinds[k].Promised += r.Size;
          kinds[k].InRam += r.InRam;
          if (!seen[k]) { seen[k] = true; kinds[k].Blocks++; }
        }
      }
      return kinds;
    }

    // The private blocks by their exact size: an allocator, or the driver, always takes the same one.
    public static Kind[] Sizes(List<Region> all, int most) {
      Dictionary<string, Kind> d = new Dictionary<string, Kind>();
      foreach (KeyValuePair<ulong, List<Region>> b in ByBlock(all)) {
        ulong used = 0, ram = 0;
        bool wc = false;
        foreach (Region r in b.Value) {
          if (r.State != Commit || r.Type != Private) continue;
          used += r.Size;
          ram += r.InRam;
          wc |= (r.Protect & WriteCombine) != 0;
        }
        if (used > 0) Add(d, (Span(b.Value) / 1024) + " KB" + (wc ? ", write-combined" : ""), used, ram);
      }
      return Largest(d, most);
    }

    // Files by name, with the folder they are in and no more: a whole path can hold the user's name.
    public static Kind[] Files(List<Region> all, int most) {
      Dictionary<string, Kind> d = new Dictionary<string, Kind>();
      foreach (KeyValuePair<ulong, List<Region>> b in ByBlock(all)) {
        ulong used = 0, ram = 0;
        string file = null;
        foreach (Region r in b.Value) {
          if (r.State != Commit || r.Type != Mapped || r.File == null) continue;
          used += r.Size;
          ram += r.InRam;
          file = r.File;
        }
        if (file == null) continue;
        string[] parts = file.Split('\\');
        Add(d, parts.Length > 1 ? parts[parts.Length - 2] + "\\" + parts[parts.Length - 1] : file, used, ram);
      }
      return Largest(d, most);
    }

    static SortedDictionary<ulong, List<Region>> ByBlock(List<Region> all) {
      SortedDictionary<ulong, List<Region>> d = new SortedDictionary<ulong, List<Region>>();
      foreach (Region r in all) {
        List<Region> l;
        if (!d.TryGetValue(r.Block, out l)) d[r.Block] = l = new List<Region>();
        l.Add(r);
      }
      return d;
    }
    static ulong Span(List<Region> block) {
      ulong n = 0;
      foreach (Region r in block) n += r.Size;
      return n;
    }
    static void Add(Dictionary<string, Kind> d, string name, ulong used, ulong ram) {
      Kind k;
      if (!d.TryGetValue(name, out k)) { d[name] = k = new Kind(); k.Name = name; }
      k.Promised += used;
      k.InRam += ram;
      k.Blocks++;
    }
    static Kind[] Largest(Dictionary<string, Kind> d, int most) {
      List<Kind> l = new List<Kind>(d.Values);
      l.Sort(delegate(Kind a, Kind b) { return b.Promised.CompareTo(a.Promised); });
      if (l.Count > most) l.RemoveRange(most, l.Count - most);
      return l.ToArray();
    }
  }
}
'@
}

function Mb($bytes) { [math]::Round([double]$bytes / 1MB, 1) }
function Show-Mb($mb) { if ($null -eq $mb) { '' } else { ([double]$mb).ToString('N0', [cultureinfo]::InvariantCulture) } }
function ConvertTo-Row($kind, [bool]$ram) {
  [pscustomobject]@{ name = $kind.Name; promised = Mb $kind.Promised; inRam = $(if ($ram) { Mb $kind.InRam }); blocks = $kind.Blocks }
}

# What Windows counts for the program, all graphics cards together (Task Manager's figures: a second opinion, no more).
# $null when this PC has no such counters.
function Get-Card([int]$ProcessId) {
  try {
    $rows = @(Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -ErrorAction Stop |
      Where-Object { $_.Name -like "pid_${ProcessId}_*" })
    if ($rows.Count) {
      $sum = { param($p) Mb (($rows | Measure-Object $p -Sum).Sum) }
      [pscustomobject]@{ onCard = & $sum LocalUsage; inPcRam = & $sum NonLocalUsage; promised = & $sum TotalCommitted }
    }
  } catch { $null }
}

function Get-Reading([Diagnostics.Process]$Process, [string]$Label, [bool]$Ram) {
  $h = [DcsRam.Reader]::Open($Process.Id)
  try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $t = [DcsRam.Reader]::ReadTotals($h)
    $all = [DcsRam.Reader]::Walk($h, $Ram)
    $took = $clock.Elapsed.TotalSeconds
  } finally { [DcsRam.Reader]::Close($h) }
  $kinds = @([DcsRam.Reader]::Sum($all) | ForEach-Object { ConvertTo-Row $_ $Ram })
  # Rows 0 to 3 are the private ones: what is promised beyond them lies in no block the program can see.
  $visible = ($kinds[0..3] | Measure-Object promised -Sum).Sum
  [pscustomobject]@{
    format = 'ramsnap/1'; time = (Get-Date).ToString('s'); label = $Label
    program = $Process.ProcessName; id = $Process.Id; started = $Process.StartTime.ToString('s'); seconds = [math]::Round($took, 2)
    promised = Mb $t.Promised; promisedPeak = Mb $t.PeakPromised; inRam = Mb $t.InRam; inRamPeak = Mb $t.PeakInRam
    notVisible = [math]::Round([math]::Max(0, (Mb $t.Promised) - $visible), 1)
    pc = [pscustomobject]@{ ram = Mb $t.PcRam; ramFree = Mb $t.PcRamFree; promised = Mb $t.PcPromised; promiseLimit = Mb $t.PcPromiseLimit }
    card = Get-Card $Process.Id
    kinds = $kinds
    sizes = @([DcsRam.Reader]::Sizes($all, 12) | ForEach-Object { ConvertTo-Row $_ $Ram })
    files = @([DcsRam.Reader]::Files($all, 12) | ForEach-Object { ConvertTo-Row $_ $Ram })
  }
}

# The last reading in the file of the same run of the program, or $null.
function Get-Before([string]$File, $Now) {
  if (-not (Test-Path -LiteralPath $File)) { return $null }
  $last = $null
  foreach ($line in [IO.File]::ReadAllLines($File)) {
    try { $r = $line | ConvertFrom-Json } catch { continue }
    # PowerShell 7 makes a date of the text; 5.1 leaves it.
    if ($r.format -eq 'ramsnap/1' -and $r.id -eq $Now.id -and ([datetime]$r.started) -eq ([datetime]$Now.started)) { $last = $r }
  }
  $last
}

function Format-Reading($r, $before) {
  $row = '  {0,-30} {1,10} {2,10} {3,8} {4,10}'
  $change = { param($now, $then) if ($null -ne $then) { ([double]$now - [double]$then).ToString('+#,0;-#,0;0', [cultureinfo]::InvariantCulture) } else { '' } }
  "$($r.program) $($r.id), $($r.time)$(if ($r.label) { ", $($r.label)" }) (MB, read in $($r.seconds.ToString([cultureinfo]::InvariantCulture)) s)"
  "  promised to it $(Show-Mb $r.promised) (most $(Show-Mb $r.promisedPeak)), in RAM $(Show-Mb $r.inRam) (most $(Show-Mb $r.inRamPeak))"
  "  the PC: $(Show-Mb $r.pc.ramFree) of $(Show-Mb $r.pc.ram) RAM free, $(Show-Mb $r.pc.promised) of $(Show-Mb $r.pc.promiseLimit) promised to all programs"
  if ($r.card) { "  graphics cards: $(Show-Mb $r.card.onCard) on the card, $(Show-Mb $r.card.inPcRam) in the PC's RAM, $(Show-Mb $r.card.promised) promised" }
  else { '  graphics cards: n/a' }
  ''
  $row -f 'its own', 'promised', 'in RAM', 'blocks', $(if ($before) { 'change' } else { '' })
  for ($i = 0; $i -lt 4; $i++) {
    $k = $r.kinds[$i]
    $row -f $k.name, (Show-Mb $k.promised), (Show-Mb $k.inRam), $k.blocks, $(if ($before) { & $change $k.promised $before.kinds[$i].promised } else { '' })
  }
  $row -f 'not visible', (Show-Mb $r.notVisible), '', '', $(if ($before) { & $change $r.notVisible $before.notVisible } else { '' })
  ''
  $row -f 'not counted as its own', 'size', 'in RAM', 'blocks', $(if ($before) { 'change' } else { '' })
  for ($i = 4; $i -lt 7; $i++) {
    $k = $r.kinds[$i]
    $row -f $k.name, (Show-Mb $k.promised), (Show-Mb $k.inRam), $k.blocks, $(if ($before) { & $change $k.promised $before.kinds[$i].promised } else { '' })
  }
  foreach ($list in @(@('its own, by size of block', $r.sizes), @('largest files', $r.files))) {
    if (-not @($list[1]).Count) { continue }
    ''
    $row -f $list[0], 'size', 'in RAM', 'blocks', ''
    foreach ($k in $list[1]) { $row -f $k.name, (Show-Mb $k.promised), (Show-Mb $k.inRam), $k.blocks, '' }
  }
  ''
}

if ($Library) { return }  # the test wants the functions alone

if ([IntPtr]::Size -ne 8) { Write-Output 'this is the 32-bit PowerShell, it cannot read a 64-bit program: start the other one'; exit 1 }

$found = @(if ($Id) { Get-Process -Id $Id -ErrorAction SilentlyContinue } else { Get-Process -Name ($Name -replace '\.exe$', '') -ErrorAction SilentlyContinue })
if (-not $found.Count) { Write-Output "$(if ($Id) { "process $Id" } else { $Name }) is not running"; exit 1 }
$process = $found | Sort-Object WorkingSet64 -Descending | Select-Object -First 1
for ($n = 1; $n -le $Times; $n++) {
  if ($n -gt 1) { Start-Sleep -Seconds $Every }
  if ($process.HasExited) { Write-Output "$($process.ProcessName) has ended"; break }
  try { $r = Get-Reading $process $Label (-not $NoRam) }
  catch {
    Write-Output "$($process.ProcessName) cannot be asked: $($_.Exception.GetBaseException().Message). If it runs as administrator, this has to as well."
    exit 1
  }
  $before = Get-Before $Out $r
  [IO.File]::AppendAllText($Out, ($r | ConvertTo-Json -Depth 5 -Compress) + "`n")
  Format-Reading $r $before
}
Write-Output "readings are in $Out"
exit 0
