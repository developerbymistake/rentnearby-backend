# Makes the picture files the k6 scripts need, into loadtest/face/assets/. NOT RUN by an agent. Windows PowerShell 5.1 (System.Drawing).
#   powershell -NoProfile -File loadtest/face/tools/make_assets.ps1
# frame1..frame5.jpg : 480x640, JPEG quality 80, a gradient with noise (about the size a phone frame has after the app compresses it).
#   Valid for the API checks (magic bytes, header size >= 160 px, 5 frames together under 1 MiB) and for the FAKE worker.
#   They show NO face: the REAL worker rejects them (no face found), which is a valid but different outcome. Real-model runs use real consenting
#   staff pictures instead (README, "Real-model runs"): copy them over frame1..5.jpg.
# poison.jpg : valid JPEG start, a start-of-frame segment that declares 480x640 so the API's header-only size check passes, then bytes that
#   cannot be decoded. For F9 with the real worker.
Add-Type -AssemblyName System.Drawing
$dir = Join-Path $PSScriptRoot '..\assets'
New-Item -ItemType Directory -Force $dir | Out-Null
$codec = [System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
$params = New-Object System.Drawing.Imaging.EncoderParameters 1
$params.Param[0] = New-Object System.Drawing.Imaging.EncoderParameter ([System.Drawing.Imaging.Encoder]::Quality), 80L
$rand = New-Object System.Random 42
foreach ($i in 1..5) {
  $bmp = New-Object System.Drawing.Bitmap 480, 640
  for ($y = 0; $y -lt 640; $y += 2) { for ($x = 0; $x -lt 480; $x += 2) {
    $v = [int](($x + $y + $i * 20) % 200) + $rand.Next(0, 40)
    $c = [System.Drawing.Color]::FromArgb([Math]::Min(255, $v), [Math]::Min(255, 255 - $v), 128)
    $bmp.SetPixel($x, $y, $c); $bmp.SetPixel($x + 1, $y, $c); $bmp.SetPixel($x, $y + 1, $c); $bmp.SetPixel($x + 1, $y + 1, $c)
  } }
  $bmp.Save((Join-Path $dir "frame$i.jpg"), $codec, $params)
  $bmp.Dispose()
}
# SOI, APP0 (JFIF), SOF0 (8-bit, 640 high, 480 wide, 3 components), then junk, EOI.
$head = [byte[]](0xFF,0xD8, 0xFF,0xE0,0x00,0x10,0x4A,0x46,0x49,0x46,0x00,0x01,0x01,0x00,0x00,0x01,0x00,0x01,0x00,0x00,
                 0xFF,0xC0,0x00,0x11,0x08,0x02,0x80,0x01,0xE0,0x03,0x01,0x22,0x00,0x02,0x11,0x01,0x03,0x11,0x01)
$junk = New-Object byte[] 20000
(New-Object System.Random 7).NextBytes($junk)
$junk = $junk | ForEach-Object { if ($_ -eq 0xFF) { [byte]0xFE } else { $_ } }
[System.IO.File]::WriteAllBytes((Join-Path $dir 'poison.jpg'), [byte[]]($head + $junk + [byte[]](0xFF,0xD9)))
$total = (1..3 | ForEach-Object { (Get-Item (Join-Path $dir "frame$_.jpg")).Length } | Measure-Object -Sum).Sum
Write-Host "Wrote assets to $dir. 3 frames = $total bytes (all frames together must stay <= 1048576)."
