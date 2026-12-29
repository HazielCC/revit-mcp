# Compila RevitMcp.dll con herramientas que ya existen en el equipo (sin instalar nada).
#   - Compilador: Roslyn csc.exe de Visual Studio Build Tools
#   - Referencias: runtime .NET 8 instalado + RevitAPI/RevitAPIUI de Revit 2025
# Uso:  powershell -ExecutionPolicy Bypass -File build.ps1      (Revit debe estar CERRADO si ya cargo la DLL)
$ErrorActionPreference = 'Stop'
$here  = Split-Path -Parent $MyInvocation.MyCommand.Path
$revit = 'C:\Program Files\Autodesk\Revit 2025'

$csc = Get-ChildItem 'C:\Program Files (x86)\Microsoft Visual Studio', 'C:\Program Files\Microsoft Visual Studio' `
        -Recurse -Filter csc.exe -ErrorAction SilentlyContinue |
       Where-Object { $_.FullName -match '\\Roslyn\\csc\.exe$' } | Select-Object -First 1
if (-not $csc) { throw 'No se encontro Roslyn csc.exe (Visual Studio Build Tools).' }

$rt = Get-ChildItem 'C:\Program Files\dotnet\shared\Microsoft.NETCore.App' -Directory |
      Where-Object { $_.Name -like '8.*' } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $rt) { throw 'No se encontro el runtime .NET 8.' }

foreach ($dll in 'RevitAPI.dll', 'RevitAPIUI.dll') {
    if (-not (Test-Path (Join-Path $revit $dll))) { throw "No se encontro $dll en $revit" }
}

$bin = Join-Path $here 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
$out = Join-Path $bin 'RevitMcp.dll'

$refs = New-Object System.Collections.Generic.List[string]
foreach ($f in Get-ChildItem $rt.FullName -Filter *.dll) {
    try { [void][Reflection.AssemblyName]::GetAssemblyName($f.FullName); $refs.Add($f.FullName) } catch { }   # solo administrados
}
$refs.Add((Join-Path $revit 'RevitAPI.dll'))
$refs.Add((Join-Path $revit 'RevitAPIUI.dll'))

$rsp = Join-Path $bin 'build.rsp'
$lines = @('/nologo', '/noconfig', '/nostdlib+', '/target:library', '/optimize+', '/deterministic',
           '/langversion:latest', '/warn:4', "/out:`"$out`"")
foreach ($r in $refs) { $lines += "/reference:`"$r`"" }
$lines += "`"$(Join-Path $here 'RevitMcp.cs')`""
$lines += "`"$(Join-Path $here 'Review.cs')`""
$lines += "`"$(Join-Path $here 'Families.cs')`""
$lines += "`"$(Join-Path $here 'Plumbing.cs')`""
$lines += "`"$(Join-Path $here 'Documentation.cs')`""
$lines += "`"$(Join-Path $here 'Sheets.cs')`""
$lines += "`"$(Join-Path $here 'Routing.cs')`""
$lines += "`"$(Join-Path $here 'Extras.cs')`""
$lines += "`"$(Join-Path $here 'Materials.cs')`""
$lines += "`"$(Join-Path $here 'Layers.cs')`""
$lines += "`"$(Join-Path $here 'FamilyMaker.cs')`""
$lines += "`"$(Join-Path $here 'Electrical.cs')`""
$lines += "`"$(Join-Path $here 'PipeNetwork.cs')`""
$lines += "`"$(Join-Path $here 'ArchDocs.cs')`""
$lines += "`"$(Join-Path $here 'FamilyBlocks.cs')`""
$lines += "`"$(Join-Path $here 'Home.cs')`""
$lines += "`"$(Join-Path $here 'Verify.cs')`""
$lines += "`"$(Join-Path $here 'Exports.cs')`""
$lines += "`"$(Join-Path $here 'Modeling.cs')`""
Set-Content -Path $rsp -Value $lines -Encoding UTF8

Write-Host "csc:      $($csc.FullName)"
Write-Host "runtime:  $($rt.FullName)"
& $csc.FullName "@$rsp"
if ($LASTEXITCODE -ne 0) { throw "Fallo la compilacion (codigo $LASTEXITCODE)." }

# Manifiesto del add-in (apunta a la DLL recien compilada)
$manifest = Join-Path $bin 'RevitMcp.addin'
@"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>Revit MCP</Name>
    <Assembly>$out</Assembly>
    <AddInId>6f1c7a52-3b0e-4d6b-9a41-2f5d8c3e7b19</AddInId>
    <FullClassName>RevitMcp.App</FullClassName>
    <VendorId>REVITMCP</VendorId>
    <VendorDescription>Revit MCP (local)</VendorDescription>
  </AddIn>
</RevitAddIns>
"@ | Set-Content -Path $manifest -Encoding UTF8

Write-Host "OK  DLL:       $out"
Write-Host "OK  Manifiesto: $manifest"
