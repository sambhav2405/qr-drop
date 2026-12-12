# Run as administrator. Lets only QR Drop accept connections, only from your own Wi-Fi / hotspot.
$app = "$PSScriptRoot\app\QRDrop.exe"
# remove the block rules Windows made, and the rules of the one-time test program
Get-NetFirewallApplicationFilter | Where-Object { $_.Program -like '*\qrdrop.exe' -or $_.Program -like '*\scratchpad\h\out\h.exe' } |
    Get-NetFirewallRule | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName 'QR Drop' -Direction Inbound -Action Allow -Program $app -Protocol TCP -LocalPort 47821 -RemoteAddress LocalSubnet -Profile Any | Out-Null
Write-Host 'Done. QR Drop can now receive from your phone.' -ForegroundColor Green
