param([Parameter(Mandatory)][string]$OutputDirectory)

Add-Type -AssemblyName System.Drawing

$navy = [Drawing.Color]::FromArgb(19, 26, 38)
$mint = [Drawing.Color]::FromArgb(113, 231, 183)
$muted = [Drawing.Color]::FromArgb(174, 187, 206)
$amber = [Drawing.Color]::FromArgb(255, 199, 110)
$white = [Drawing.Color]::FromArgb(247, 250, 254)
$power = [Drawing.SolidBrush]::new($mint)
$warning = [Drawing.SolidBrush]::new($amber)
$text = [Drawing.SolidBrush]::new($white)
$dim = [Drawing.SolidBrush]::new($muted)
$outline = [Drawing.Pen]::new($mint, 2)
$title = [Drawing.Font]::new('Segoe UI', 23, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
$label = [Drawing.Font]::new('Segoe UI', 16, [Drawing.FontStyle]::Regular, [Drawing.GraphicsUnit]::Pixel)
$number = [Drawing.Font]::new('Segoe UI', 20, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)

try {
    foreach ($asset in @{'StoreLogo.png' = 50; 'Square44x44Logo.png' = 44; 'Square150x150Logo.png' = 150}.GetEnumerator()) {
        $bitmap = [Drawing.Bitmap]::new($asset.Value, $asset.Value)
        $canvas = [Drawing.Graphics]::FromImage($bitmap)
        try {
            $canvas.Clear($navy)
            $canvas.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
            $scale = $asset.Value / 32.0
            $canvas.ScaleTransform($scale, $scale)
            $canvas.DrawRectangle($outline, 6, 10, 18, 12)
            $canvas.FillRectangle($power, 9, 13, 10, 6)
            $canvas.FillRectangle($power, 25, 13, 2, 6)
            $bitmap.Save((Join-Path $OutputDirectory $asset.Key), [Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $canvas.Dispose()
            $bitmap.Dispose()
        }
    }

    $preview = [Drawing.Bitmap]::new(360, 176)
    $canvas = [Drawing.Graphics]::FromImage($preview)
    try {
        $canvas.Clear($navy)
        $canvas.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
        $canvas.DrawString('BatteryMonitor', $title, $text, 18, 14)
        $canvas.DrawString('Заряд устройств', $label, $dim, 19, 49)
        $canvas.DrawString('Keychron M5', $label, $text, 19, 84)
        $canvas.DrawString('24%', $number, $warning, 281, 80)
        $canvas.DrawString('Razer Barracuda X', $label, $text, 19, 119)
        $canvas.DrawString('74%', $number, $power, 281, 115)
        $preview.Save((Join-Path $OutputDirectory 'BatteryCardPreview.png'), [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $canvas.Dispose()
        $preview.Dispose()
    }
} finally {
    $power.Dispose()
    $warning.Dispose()
    $text.Dispose()
    $dim.Dispose()
    $outline.Dispose()
    $title.Dispose()
    $label.Dispose()
    $number.Dispose()
}
