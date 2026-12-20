# Generates src/LlanoCool/app.ico (two "l" letters in a gradient on a dark rounded square).
# Usage: pwsh -File tools/make-icon.ps1 -Out <folder>
param([string]$Out)
Add-Type -AssemblyName System.Drawing
$C = [System.Drawing.Color]
function Grad($x0,$y0,$x1,$y1) {
  $b = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.PointF($x0,$y0)),(New-Object System.Drawing.PointF($x1,$y1)),$C::White,$C::White)
  $cb = New-Object System.Drawing.Drawing2D.ColorBlend
  $cb.Colors = @($C::FromArgb(0xC1,0xFB,0x6A),$C::FromArgb(0x47,0xA8,0xF5),$C::FromArgb(0x8A,0x5C,0xFF)); $cb.Positions=@(0,0.5,1)
  $b.InterpolationColors = $cb; $b
}
function RR($x,$y,$w,$h,$r){ $p=New-Object System.Drawing.Drawing2D.GraphicsPath; $d=2*$r
  $p.AddArc($x,$y,$d,$d,180,90);$p.AddArc($x+$w-$d,$y,$d,$d,270,90);$p.AddArc($x+$w-$d,$y+$h-$d,$d,$d,0,90);$p.AddArc($x,$y+$h-$d,$d,$d,90,90);$p.CloseFigure();$p }
function Render([int]$n) {
  $bmp = New-Object System.Drawing.Bitmap($n,$n,[System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $g = [System.Drawing.Graphics]::FromImage($bmp); $g.SmoothingMode='AntiAlias'; $g.PixelOffsetMode='HighQuality'
  $s = $n/256.0; $g.ScaleTransform($s,$s)
  $small = $n -le 24
  $m = if($small){4}else{10}; $bw = if($small){18}elseif($n -le 48){13}else{10}
  $bg = RR $m $m (256-2*$m) (256-2*$m) 56
  $g.FillPath((New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.PointF(0,0)),(New-Object System.Drawing.PointF(0,256)),$C::FromArgb(0x22,0x37,0x60),$C::FromArgb(0x10,0x1E,0x40))),$bg)
  $g.DrawPath((New-Object System.Drawing.Pen((Grad 0 0 256 256),$bw)),$bg)
  # two lowercase "l" with a hook to the right at the bottom
  $lw = if($small){40}else{34}; $top=56; $bot=196; $r=26
  $pen = New-Object System.Drawing.Pen((Grad 60 40 200 220),$lw); $pen.StartCap='Round'; $pen.EndCap='Round'; $pen.LineJoin='Round'
  foreach($x in @(76,150)) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddLine($x,$top,$x,$bot-$r); $p.AddArc($x,$bot-2*$r,2*$r,2*$r,180,-90); $p.AddLine($x+$r,$bot,$x+$r+4,$bot)
    $g.DrawPath($pen,$p)
  }
  $g.Dispose(); $bmp
}
$sizes = 16,24,32,48,64,128,256
$imgs = foreach($n in $sizes){ $b=Render $n; $ms=New-Object System.IO.MemoryStream; $b.Save($ms,[System.Drawing.Imaging.ImageFormat]::Png); if($n -eq 256){$b.Save("$Out\preview256.png")}; if($n -eq 16){$b.Save("$Out\preview16.png")}; if($n -eq 32){$b.Save("$Out\preview32.png")}; ,$ms.ToArray() }
# ICO with PNG entries
$fs = New-Object System.IO.MemoryStream; $w = New-Object System.IO.BinaryWriter($fs)
$w.Write([uint16]0);$w.Write([uint16]1);$w.Write([uint16]$sizes.Count)
$off = 6 + 16*$sizes.Count
for($i=0;$i -lt $sizes.Count;$i++){ $n=$sizes[$i]; $d=$imgs[$i]
  $w.Write([byte]($n % 256));$w.Write([byte]($n % 256));$w.Write([byte]0);$w.Write([byte]0);$w.Write([uint16]1);$w.Write([uint16]32);$w.Write([uint32]$d.Length);$w.Write([uint32]$off); $off+=$d.Length }
foreach($d in $imgs){ $w.Write($d) }
[System.IO.File]::WriteAllBytes("$Out\app.ico",$fs.ToArray())
"ok"
