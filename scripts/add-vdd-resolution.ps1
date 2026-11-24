[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateRange(160, 8192)]
    [int] $Width,

    [Parameter(Mandatory)]
    [ValidateRange(160, 8192)]
    [int] $Height,

    [ValidateRange(24, 240)]
    [int] $RefreshRate = 60,

    [string] $ConfigPath = 'C:\VirtualDisplayDriver\vdd_settings.xml',

    [switch] $Apply
)

$ErrorActionPreference = 'Stop'
$landscapeWidth = [Math]::Max($Width, $Height)
$landscapeHeight = [Math]::Min($Width, $Height)
if ($landscapeWidth % 2 -ne 0 -or $landscapeHeight % 2 -ne 0) {
    throw 'Use even dimensions for SideDeck H.264 video.'
}

$path = (Get-Item -LiteralPath $ConfigPath).FullName
$originalHash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
$document = [System.Xml.XmlDocument]::new()
$document.PreserveWhitespace = $true
$xmlSettings = [System.Xml.XmlReaderSettings]::new()
$xmlSettings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
$reader = [System.Xml.XmlReader]::Create($path, $xmlSettings)
try { $document.Load($reader) } finally { $reader.Dispose() }

$resolutions = $document.SelectSingleNode('/vdd_settings/resolutions')
if ($null -eq $resolutions) { throw 'Missing /vdd_settings/resolutions. Check the driver configuration path.' }

$modePath = "resolution[normalize-space(width)='$landscapeWidth' and normalize-space(height)='$landscapeHeight']"
if ($null -ne $resolutions.SelectSingleNode($modePath)) {
    Write-Output "$landscapeWidth x $landscapeHeight is already present. No update needed."
    return
}
if (!$Apply) {
    Write-Output "Preview: add $landscapeWidth x $landscapeHeight @ $RefreshRate Hz to $path. Use -Apply to write."
    return
}

$mode = $document.CreateElement('resolution')
$fields = [ordered]@{
    width = $landscapeWidth
    height = $landscapeHeight
    refresh_rate = $RefreshRate
}
foreach ($field in $fields.GetEnumerator()) {
    $node = $document.CreateElement($field.Key)
    $node.InnerText = [string]$field.Value
    [void]$mode.AppendChild($node)
}
[void]$resolutions.AppendChild($mode)

$backup = "$path.bak.$(Get-Date -Format 'yyyyMMdd-HHmmss-fff')"
$pending = "$path.sidedeck.$([Guid]::NewGuid().ToString('N'))"
$document.Save($pending)
if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $originalHash) {
    throw 'The configuration changed during preparation. Run the command again.'
}
[System.IO.File]::Replace($pending, $path, $backup)
Write-Output "Added $landscapeWidth x $landscapeHeight @ $RefreshRate Hz."
Write-Output "Original saved to $backup."
