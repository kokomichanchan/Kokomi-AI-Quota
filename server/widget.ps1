# Desktop widget and tray icon. ASCII only: every visible string comes from the local service (/api/widget).
param(
  [int]$Port = 47831,
  [string]$DataDir = (Join-Path $env:USERPROFILE '.ai-quota'),
  [string]$IconPath = '',
  [string]$Token = '',
  [string]$Snapshot = '',
  [double]$SnapshotScale = 2,
  [switch]$SnapshotExpanded
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms, System.Drawing

$base = "http://127.0.0.1:$Port"
$prefsFile = Join-Path $DataDir 'widget.json'
$logFile = Join-Path $DataDir 'widget.log'

function Write-Log($message) {
  $line = ''
  if ($message -is [System.Management.Automation.ErrorRecord]) { $line = ' ({0}:{1})' -f (Split-Path $message.InvocationInfo.ScriptName -Leaf), $message.InvocationInfo.ScriptLineNumber }
  try { Add-Content -LiteralPath $logFile -Value ('{0} {1}{2}' -f (Get-Date -Format s), $message, $line) -Encoding UTF8 } catch {}
}

# one widget per port: a newer one waits for the old one to notice it is outdated
$mutex = $null
if (-not $Snapshot) {
  $mutex = New-Object System.Threading.Mutex($false, "Local\KoukoumiAiWidget$Port")
  try { if (-not $mutex.WaitOne(15000)) { exit 0 } } catch [System.Threading.AbandonedMutexException] {}
}

$prefs = @{ left = $null; top = $null; bottom = $null; zoom = 1; recall = 0; expanded = @{}; notified = @{} }
try {
  $saved = Get-Content -LiteralPath $prefsFile -Raw -Encoding UTF8 | ConvertFrom-Json
  if ($null -ne $saved.left) { $prefs.left = [double]$saved.left }
  if ($null -ne $saved.top) { $prefs.top = [double]$saved.top }
  if ($null -ne $saved.bottom) { $prefs.bottom = [double]$saved.bottom }
  if ($saved.zoom) { $prefs.zoom = [math]::Min([double]2, [math]::Max([double]0.7, [double]$saved.zoom)) }
  if ($saved.recall) { $prefs.recall = [long]$saved.recall }
  foreach ($p in $saved.expanded.PSObject.Properties) { $prefs.expanded[$p.Name] = [bool]$p.Value }
  foreach ($p in $saved.notified.PSObject.Properties) { $prefs.notified[$p.Name] = [long]$p.Value }
} catch {}

function Save-Prefs {
  if ($Snapshot) { return }
  try {
    $oldest = [DateTimeOffset]::Now.ToUnixTimeSeconds() - 45 * 86400
    foreach ($key in @($prefs.notified.Keys)) { if ($prefs.notified[$key] -lt $oldest) { $prefs.notified.Remove($key) } }
    $prefs | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $prefsFile -Encoding UTF8
  } catch { Write-Log $_ }
}

function New-Client {
  $client = New-Object System.Net.WebClient
  $client.Encoding = [System.Text.Encoding]::UTF8
  $client.Proxy = $null # never send local requests through a system proxy
  $client
}

. (Join-Path $PSScriptRoot 'window.ps1')
. (Join-Path $PSScriptRoot 'strip.ps1')

function Send-Api($path, $body, $method = 'POST') {
  try {
    $client = New-Client
    $client.Headers.Add('X-AIQ', '1')
    $client.Headers.Add('Content-Type', 'application/json')
    $null = $client.UploadString("$base$path", $method, (ConvertTo-Json -InputObject $body -Compress -Depth 4))
  } catch { Write-Log $_ }
}

# ---------- look ----------
$brushes = New-Object System.Windows.Media.BrushConverter
function Get-Brush($color) { $brushes.ConvertFromString($color) }

# the service sends both versions of the skin; this machine knows whether apps are light or dark
function Get-Look($m) {
  $theme = $m.theme
  if ($theme -eq 'auto') {
    $light = 0
    try { $light = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize').AppsUseLightTheme } catch {}
    $theme = 'dark'
    if ($light -eq 1) { $theme = 'light' }
  }
  $look = @{}
  foreach ($token in $m.skin.$theme.PSObject.Properties) { $look[$token.Name] = $token.Value }
  $look
}

function New-Gradient($colors, $angle) {
  $colors = @($colors)
  if ($colors.Count -eq 1) { return Get-Brush $colors[0] }
  $stops = New-Object System.Windows.Media.GradientStopCollection
  for ($i = 0; $i -lt $colors.Count; $i++) {
    $stops.Add((New-Object System.Windows.Media.GradientStop([System.Windows.Media.ColorConverter]::ConvertFromString($colors[$i]), ($i / ($colors.Count - 1)))))
  }
  New-Object System.Windows.Media.LinearGradientBrush($stops, [double]$angle)
}

function New-Shadow($shadow) {
  if (-not $shadow) { return $null }
  $effect = New-Object System.Windows.Media.Effects.DropShadowEffect
  $effect.Color = [System.Windows.Media.ColorConverter]::ConvertFromString($shadow.color)
  $effect.BlurRadius = $shadow.blur
  $effect.ShadowDepth = $shadow.depth
  $effect.Direction = $shadow.direction
  $effect.Opacity = $shadow.opacity
  $effect
}

# the desktop picture, shrunk to a few pixels: stretched again it is only its colours
$script:paperStamp = ''
$script:paper = $null
function Get-Wallpaper {
  try {
    $file = Join-Path $env:APPDATA 'Microsoft\Windows\Themes\TranscodedWallpaper'
    if (-not (Test-Path -LiteralPath $file)) { $file = (Get-ItemProperty 'HKCU:\Control Panel\Desktop').WallPaper }
    if (-not $file -or -not (Test-Path -LiteralPath $file)) { return $null }
    $stamp = "$file|$((Get-Item -LiteralPath $file -Force).LastWriteTimeUtc.Ticks)"
    if ($stamp -ne $script:paperStamp) {
      $image = New-Object System.Windows.Media.Imaging.BitmapImage
      $image.BeginInit()
      $image.CacheOption = 'OnLoad'
      $image.CreateOptions = 'IgnoreImageCache'
      $image.DecodePixelWidth = 12
      $image.UriSource = New-Object System.Uri($file)
      $image.EndInit()
      $script:paper = New-Object System.Windows.Media.ImageBrush($image)
      $script:paper.Stretch = 'UniformToFill'
      $script:paper.Viewbox = New-Object System.Windows.Rect(0.1, 0.1, 0.8, 0.8) # its outermost pixels fade out
      $script:paperStamp = $stamp
    }
    $script:paper
  } catch { $null }
}

function New-ScanLines($color) {
  if (-not $color) { return $null }
  $line = New-Object System.Windows.Media.GeometryDrawing((Get-Brush $color), $null, (New-Object System.Windows.Media.RectangleGeometry((New-Object System.Windows.Rect(0, 0, 4, 1)))))
  $brush = New-Object System.Windows.Media.DrawingBrush($line)
  $brush.TileMode = 'Tile'
  $brush.Stretch = 'None'
  $brush.AlignmentY = 'Top'
  $brush.ViewportUnits = 'Absolute'
  $brush.Viewport = New-Object System.Windows.Rect(0, 0, 4, 3)
  $brush.ViewboxUnits = 'Absolute'
  $brush.Viewbox = New-Object System.Windows.Rect(0, 0, 4, 3)
  $brush
}

function Set-Cutout {
  $ui.Around.Clip = $null
  $width = $ui.Around.ActualWidth
  $height = $ui.Around.ActualHeight
  if (-not $pal.seeThrough -or $pal.wallpaper -or $width -lt 2 -or $height -lt 2) { return }
  $outside = New-Object System.Windows.Media.RectangleGeometry((New-Object System.Windows.Rect(-20, -20, ($width + 40), ($height + 40))))
  $inside = New-Object System.Windows.Media.RectangleGeometry((New-Object System.Windows.Rect(0.5, 0.5, ($width - 1), ($height - 1))), $pal.radius, $pal.radius)
  $ui.Around.Clip = New-Object System.Windows.Media.CombinedGeometry([System.Windows.Media.GeometryCombineMode]::Exclude, $outside, $inside)
}

function Set-Skin {
  foreach ($name in 'card', 'line', 'ink', 'ink2', 'hover') { $window.Resources[$name] = Get-Brush $pal[$name] }
  $fill = Get-Brush $pal.card
  if ($pal.fill) { $fill = New-Gradient $pal.fill $pal.angle }
  $round = New-Object System.Windows.CornerRadius($pal.radius)
  foreach ($name in 'Glow', 'Shadow', 'Fill', 'Sheen', 'Scan', 'Card') { $ui[$name].CornerRadius = $round }
  $ui.Lens.CornerRadius = New-Object System.Windows.CornerRadius([math]::Max(0, $pal.radius - 1))
  # what casts the shadow has to be solid; under a see-through skin its inside is cut out
  $ui.Glow.Background = $null
  if ($pal.glow) { $ui.Glow.Background = Get-Brush $pal.card }
  $ui.Glow.Effect = New-Shadow $pal.glow
  $ui.Shadow.Background = $null
  if ($pal.shadow) { $ui.Shadow.Background = Get-Brush $pal.card }
  $ui.Shadow.Effect = New-Shadow $pal.shadow
  if ($pal.wallpaper) {
    $paper = Get-Wallpaper
    if ($paper) { $ui.Glow.Background = Get-Brush $pal.card; $ui.Shadow.Background = $paper }
  }
  $ui.Fill.Background = $fill
  Set-Cutout
  $ui.Sheen.Background = $null
  if ($pal.sheen) { $ui.Sheen.Background = New-Gradient $pal.sheen 90 }
  $ui.Lens.Opacity = $pal.lens
  $ui.Scan.Background = New-ScanLines $pal.scan
  $ui.Card.BorderThickness = New-Object System.Windows.Thickness($pal.edgeWidth)
  $ui.Card.BorderBrush = Get-Brush $pal.line
  if ($pal.edge) { $ui.Card.BorderBrush = New-Gradient $pal.edge $pal.angle }
  $halo = $null
  if ($pal.halo) {
    $halo = New-Object System.Windows.Media.Effects.DropShadowEffect
    $color = [System.Windows.Media.ColorConverter]::ConvertFromString($pal.halo)
    $halo.Opacity = $color.A / 255
    $halo.Color = [System.Windows.Media.Color]::FromRgb($color.R, $color.G, $color.B)
    $halo.ShadowDepth = 0
    $halo.BlurRadius = 4
  }
  $ui.Body.Effect = $halo
  $font = 'Segoe UI, Microsoft YaHei UI'
  if ($pal.font) { $font = $pal.font }
  $window.FontFamily = New-Object System.Windows.Media.FontFamily($font)
  $mode = 'Auto'
  if ($pal.aliased) { $mode = 'Aliased' }
  [System.Windows.Media.TextOptions]::SetTextRenderingMode($window, $mode)
}

$xaml = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="KoukoumiAiWidget" WindowStyle="None" AllowsTransparency="True" Background="Transparent" ShowInTaskbar="False"
        ResizeMode="NoResize" SizeToContent="Height" Width="280" ShowActivated="False"
        FontFamily="Segoe UI, Microsoft YaHei UI" FontSize="12" TextOptions.TextFormattingMode="Display" UseLayoutRounding="True">
  <Window.Resources>
    <Style x:Key="Button" TargetType="Border">
      <Setter Property="DockPanel.Dock" Value="Right"/>
      <Setter Property="Width" Value="19"/>
      <Setter Property="Height" Value="21"/>
      <Setter Property="CornerRadius" Value="5"/>
      <Setter Property="Cursor" Value="Hand"/>
      <Setter Property="Background" Value="Transparent"/>
      <Style.Triggers><Trigger Property="IsMouseOver" Value="True"><Setter Property="Background" Value="{DynamicResource hover}"/></Trigger></Style.Triggers>
    </Style>
    <!-- drawn on a 13 pixel grid with lines on the half pixels, so they stay sharp -->
    <Style x:Key="Mark" TargetType="Path">
      <Setter Property="Width" Value="13"/>
      <Setter Property="Height" Value="13"/>
      <Setter Property="Stroke" Value="{DynamicResource ink2}"/>
      <Setter Property="StrokeThickness" Value="1"/>
      <Setter Property="StrokeStartLineCap" Value="Round"/>
      <Setter Property="StrokeEndLineCap" Value="Round"/>
      <Setter Property="StrokeLineJoin" Value="Round"/>
    </Style>
    <Style TargetType="ToolTip">
      <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="ToolTip">
        <Border Background="{DynamicResource card}" BorderBrush="{DynamicResource line}" BorderThickness="1" CornerRadius="6" Padding="8,4">
          <TextBlock Text="{TemplateBinding Content}" Foreground="{DynamicResource ink}" FontFamily="Segoe UI, Microsoft YaHei UI" FontSize="12" TextOptions.TextFormattingMode="Display"/>
        </Border>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
  </Window.Resources>
  <Grid x:Name="Stage">
  <Grid Margin="8">
    <Grid x:Name="Back">
      <Grid x:Name="Around">
        <Border x:Name="Glow"/>
        <Border x:Name="Shadow"/>
      </Grid>
      <Border x:Name="Fill"/>
      <Border x:Name="Sheen" IsHitTestVisible="False"/>
      <Border x:Name="Lens" IsHitTestVisible="False" Margin="1.5" BorderThickness="4" BorderBrush="#FFFFFFFF">
        <Border.Effect><BlurEffect Radius="7"/></Border.Effect>
      </Border>
    </Grid>
    <Border x:Name="Card" Padding="4,5,4,4">
      <StackPanel x:Name="Body">
        <DockPanel Margin="6,0,2,1">
          <Border x:Name="Close" Style="{StaticResource Button}"><Path x:Name="CloseMark" Style="{StaticResource Mark}" Data="M3,3 L10,10 M10,3 L3,10"/></Border>
          <Border x:Name="Fold" Style="{StaticResource Button}"><Path x:Name="FoldMark" Style="{StaticResource Mark}"/></Border>
          <Border x:Name="Refresh" Style="{StaticResource Button}">
            <Path x:Name="RefreshMark" Style="{StaticResource Mark}" Data="M10.5,4.5 A4.5,4.5 0 1 0 11,6.5 M10.5,1.5 V4.5 H7.5" RenderTransformOrigin="0.5,0.5">
              <Path.RenderTransform><RotateTransform/></Path.RenderTransform>
            </Path>
          </Border>
          <Border x:Name="Pin" Style="{StaticResource Button}"><Path x:Name="PinMark" Style="{StaticResource Mark}" Data="M3.5,1.5 H9.5 M4.5,1.5 V5 L2.5,8.5 H10.5 L8.5,5 V1.5 M6.5,8.5 V12.5"/></Border>
          <Image x:Name="Logo" Width="20" Height="20" Margin="0,0,6,0" RenderOptions.BitmapScalingMode="HighQuality"/>
          <StackPanel Orientation="Horizontal">
            <TextBlock x:Name="Title" FontWeight="SemiBold" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
            <TextBlock x:Name="When" FontSize="11" Margin="6,1,0,0" Opacity="0.75" VerticalAlignment="Center"/>
          </StackPanel>
        </DockPanel>
        <StackPanel x:Name="List"/>
      </StackPanel>
    </Border>
    <Border x:Name="Scan" IsHitTestVisible="False"/>
  </Grid>
  </Grid>
</Window>
'@
$window = [System.Windows.Markup.XamlReader]::Parse($xaml)
$ui = @{}
foreach ($name in 'Stage', 'Back', 'Around', 'Glow', 'Shadow', 'Fill', 'Sheen', 'Lens', 'Scan', 'Card', 'Body', 'Close', 'Fold', 'Refresh', 'Pin', 'FoldMark', 'RefreshMark', 'PinMark', 'Logo', 'Title', 'When', 'List') { $ui[$name] = $window.FindName($name) }
$foldMarks = @{ $true = [System.Windows.Media.Geometry]::Parse('M3,8.5 L6.5,5 L10,8.5'); $false = [System.Windows.Media.Geometry]::Parse('M3,5 L6.5,8.5 L10,5') }

# small copies (icon-16.png, icon-20.png) were drawn for exactly that many pixels; other sizes shrink the big one
function Find-Art($size) {
  $art = $IconPath -replace '\.png$', "-$size.png"
  if (Test-Path -LiteralPath $art) { $art } else { $IconPath }
}

function Set-Logo {
  if (-not $IconPath -or -not (Test-Path -LiteralPath $IconPath)) { return }
  $screen = [System.Drawing.Graphics]::FromHwnd([IntPtr]::Zero)
  $art = Find-Art ([int](20 * $prefs.zoom * $screen.DpiX / 96))
  $screen.Dispose()
  $image = New-Object System.Windows.Media.Imaging.BitmapImage
  $image.BeginInit()
  $image.CacheOption = [System.Windows.Media.Imaging.BitmapCacheOption]::OnLoad
  $image.UriSource = New-Object System.Uri($art)
  $image.EndInit()
  $ui.Logo.Source = $image
}

# everything in the window grows by the same factor, its empty margin too
function Set-Stage {
  $zoom = $prefs.zoom
  $window.Width = 280 * $zoom
  $ui.Stage.LayoutTransform = $null
  $mode = 'Display' # sharpest at the original size, uneven at any other
  if ($zoom -ne 1) { $ui.Stage.LayoutTransform = New-Object System.Windows.Media.ScaleTransform($zoom, $zoom); $mode = 'Ideal' }
  [System.Windows.Media.TextOptions]::SetTextFormattingMode($window, $mode)
  Set-Logo
}
Set-Stage

# monospaced skins: no spaces between numbers and Chinese
function Get-Fitted($text) {
  if ($pal.tight) { return ([string]$text) -replace '(?<=[\d\u4e00-\u9fff]) (?=[\d\u4e00-\u9fff])', '' }
  [string]$text
}

function New-Text($text, $color, $size, $weight) {
  $block = New-Object System.Windows.Controls.TextBlock
  $block.Text = Get-Fitted $text
  $block.Foreground = Get-Brush $pal[$color]
  $block.FontSize = $size
  if ($weight) { $block.FontWeight = $weight }
  $block.TextTrimming = 'CharacterEllipsis'
  $block
}

function New-Split($first) {
  $grid = New-Object System.Windows.Controls.Grid
  $first = [math]::Min(100.0, [math]::Max(0.0, [double]$first))
  foreach ($share in $first, (100 - $first)) {
    $column = New-Object System.Windows.Controls.ColumnDefinition
    $column.Width = New-Object System.Windows.GridLength($share, [System.Windows.GridUnitType]::Star)
    $grid.ColumnDefinitions.Add($column)
  }
  $grid
}

function New-Pill($color, $height) {
  $border = New-Object System.Windows.Controls.Border
  $border.Height = $height
  $round = $height / 2
  if ($null -ne $pal.bar) { $round = $pal.bar }
  $border.CornerRadius = New-Object System.Windows.CornerRadius($round)
  $border.Background = Get-Brush $color
  $border
}

function New-Bar($percent, $level, $pace, $height) {
  $grid = New-Object System.Windows.Controls.Grid
  $grid.Height = $height + 3
  $grid.Margin = New-Object System.Windows.Thickness(0, 1, 0, 0)
  $null = $grid.Children.Add((New-Pill $pal.track $height))
  $fill = New-Split $percent
  $color = $pal[$level]
  if ($level -eq 'ok' -and $script:barColor) { $color = $script:barColor } # running low keeps its own colours
  $pill = New-Pill $color $height
  $script:bars += @{ pill = $pill; percent = [double]$percent }
  $null = $fill.Children.Add($pill)
  $null = $grid.Children.Add($fill)
  if ($null -ne $pace) {
    $mark = New-Split $pace
    $line = New-Object System.Windows.Shapes.Rectangle
    $line.Width = 2
    $line.Height = $height + 3
    $line.Fill = Get-Brush $pal.ink
    $line.HorizontalAlignment = 'Left'
    $line.Margin = New-Object System.Windows.Thickness(-1, 0, 0, 0)
    [System.Windows.Controls.Grid]::SetColumn($line, 1)
    $null = $mark.Children.Add($line)
    $null = $grid.Children.Add($mark)
  }
  $grid
}

function New-Line($left, $right, $level, $size, $sign) {
  $panel = New-Object System.Windows.Controls.DockPanel
  $tone = 'ink'
  if ($level -ne 'ok') { $tone = $level }
  $value = New-Text $right $tone $size 'Bold' # same size as the label, or they sit a pixel apart
  $value.Margin = New-Object System.Windows.Thickness(8, 0, 0, 0)
  $shape = Get-Shape ([string]$sign)
  if ($shape) { # a small picture behind the number says what it counts
    $mark = New-Object System.Windows.Shapes.Path
    $mark.Data = $shape
    $mark.Stretch = 'Uniform'
    $mark.Width = 10
    $mark.Height = 9
    $mark.Fill = Get-Brush $pal.ink
    $mark.Margin = New-Object System.Windows.Thickness(3, 1, 0, 0)
    $mark.VerticalAlignment = 'Center'
    [System.Windows.Controls.DockPanel]::SetDock($mark, 'Right')
    $null = $panel.Children.Add($mark)
  }
  [System.Windows.Controls.DockPanel]::SetDock($value, 'Right')
  $null = $panel.Children.Add($value)
  $null = $panel.Children.Add((New-Text $left 'ink' $size))
  $panel
}

$script:logos = @{}
function Get-Logo($path) {
  if (-not $path) { return $null }
  if (-not $script:logos.ContainsKey($path)) {
    $image = $null
    try {
      $image = New-Object System.Windows.Media.Imaging.BitmapImage
      $image.BeginInit()
      $image.CacheOption = 'OnLoad'
      $image.UriSource = New-Object System.Uri([string]$path)
      $image.EndInit()
      $image.Freeze()
    } catch { Write-Log $_; $image = $null }
    $script:logos[$path] = $image
  }
  $script:logos[$path]
}

$script:shapes = @{}
function Get-Shape($data) {
  if (-not $data) { return $null }
  if (-not $script:shapes.ContainsKey($data)) {
    $shape = $null
    try { $shape = [System.Windows.Media.Geometry]::Parse("F1 $data"); $shape.Freeze() } catch { Write-Log $_; $shape = $null }
    $script:shapes[$data] = $shape
  }
  $script:shapes[$data]
}

# the first line of an account: its logo (a dot without one), name, plan, and the value when there is one
function New-Head($account, $value, $level, $when, $quiet) {
  $panel = New-Object System.Windows.Controls.DockPanel
  $tone = 'ink'
  if ($level -ne 'ok') { $tone = $level }
  $number = New-Text $value $tone 13 'Bold'
  if ($quiet) { $number = New-Text $value 'ink2' 12 } # a remark, not the main number
  if ($value) { $number.Margin = New-Object System.Windows.Thickness(8, 0, 0, 0) }
  $number.VerticalAlignment = 'Center'
  [System.Windows.Controls.DockPanel]::SetDock($number, 'Right')
  $null = $panel.Children.Add($number)

  $flop = $script:flops[[string]$account.id]
  if ($flop) { # asked to refresh and it did not work: said for ten seconds
    $back = (Get-Brush $pal.warn).Clone()
    $back.Opacity = 0.35
    $alert = New-Object System.Windows.Controls.Border
    $alert.CornerRadius = New-Object System.Windows.CornerRadius($pal.chip)
    $alert.Background = $back
    $alert.Padding = New-Object System.Windows.Thickness(5, 1, 5, 2)
    $alert.Margin = New-Object System.Windows.Thickness(6, 1, 0, 0)
    $alert.VerticalAlignment = 'Center'
    $alert.ToolTip = [string]$flop.detail
    $alert.Child = New-Text $flop.text 'ink' 11
    [System.Windows.Controls.DockPanel]::SetDock($alert, 'Right')
    $null = $panel.Children.Add($alert)
  } elseif ($when) { # not refreshed with the others: how old its numbers are (the alert goes first)
    $mark = New-Text $when 'ink2' 11
    $mark.Opacity = 0.75
    $mark.Margin = New-Object System.Windows.Thickness(6, 1, 0, 0)
    $mark.VerticalAlignment = 'Center'
    [System.Windows.Controls.DockPanel]::SetDock($mark, 'Right')
    $null = $panel.Children.Add($mark)
  }

  $shape = Get-Shape ([string]$account.logoPath)
  $source = $null
  if (-not $shape) { $source = Get-Logo ([string]$account.logo) }
  if ($shape) {
    $mark = New-Object System.Windows.Shapes.Path
    $mark.Data = $shape
    $mark.Stretch = 'Uniform'
    $mark.Width = 18
    $mark.Height = 18
    $color = $pal.ink # black logos follow the text colour
    if ($account.logoColor) { $color = [string]$account.logoColor }
    $mark.Fill = Get-Brush $color
  } elseif ($source) {
    $mark = New-Object System.Windows.Controls.Image
    $mark.Source = $source
    $mark.Width = 18
    $mark.Height = 18
    [System.Windows.Media.RenderOptions]::SetBitmapScalingMode($mark, 'HighQuality')
  } else {
    $mark = New-Object System.Windows.Shapes.Ellipse
    $mark.Width = 8
    $mark.Height = 8
    $color = $pal.ink
    if ($account.color) { $color = [string]$account.color }
    $mark.Fill = Get-Brush $color
  }
  $mark.Margin = New-Object System.Windows.Thickness(0, 0, 6, 0)
  $mark.VerticalAlignment = 'Center'
  [System.Windows.Controls.DockPanel]::SetDock($mark, 'Left')
  $null = $panel.Children.Add($mark)

  $title = $account.title # without the plan, which has its own box
  if (-not $title) { $title = $account.name }
  $name = New-Text $title 'ink' 13
  $name.MaxWidth = 150
  $name.VerticalAlignment = 'Center'
  [System.Windows.Controls.DockPanel]::SetDock($name, 'Left')
  $null = $panel.Children.Add($name)

  if ($account.plan) {
    $chip = New-Object System.Windows.Controls.Border
    $chip.CornerRadius = New-Object System.Windows.CornerRadius($pal.chip)
    $chip.BorderBrush = Get-Brush $pal.ink2
    $chip.BorderThickness = New-Object System.Windows.Thickness(1)
    $chip.Padding = New-Object System.Windows.Thickness(5, 0, 5, 1)
    $chip.Margin = New-Object System.Windows.Thickness(6, 1, 0, 0)
    $chip.VerticalAlignment = 'Center'
    $chip.Child = New-Text $account.plan 'ink' 11
    [System.Windows.Controls.DockPanel]::SetDock($chip, 'Left')
    $null = $panel.Children.Add($chip)
  }
  if ($account.plan -and $account.scale) { # which one of the plans with that name: tinted, no outline
    $color = [string]$pal.ink2
    if ($account.color) { $color = [string]$account.color }
    $back = (Get-Brush $color).Clone()
    $back.Opacity = 0.35
    $scale = New-Object System.Windows.Controls.Border
    $scale.CornerRadius = New-Object System.Windows.CornerRadius($pal.chip)
    $scale.Background = $back
    $scale.Padding = New-Object System.Windows.Thickness(5, 1, 5, 2)
    $scale.Margin = New-Object System.Windows.Thickness(4, 1, 0, 0)
    $scale.VerticalAlignment = 'Center'
    $scale.Child = New-Text $account.scale 'ink' 11
    $scale.Child.FontWeight = 'SemiBold'
    [System.Windows.Controls.DockPanel]::SetDock($scale, 'Left')
    $null = $panel.Children.Add($scale)
  }
  if ($account.boost) { # a limited-time offer that multiplies the limits: the one loud chip
    $gift = New-Object System.Windows.Controls.Border
    $gift.CornerRadius = New-Object System.Windows.CornerRadius($pal.chip)
    $gift.Background = Get-Brush '#ffc53d'
    $gift.Padding = New-Object System.Windows.Thickness(5, 1, 5, 2)
    $gift.Margin = New-Object System.Windows.Thickness(4, 1, 0, 0)
    $gift.VerticalAlignment = 'Center'
    $gift.Child = New-Text $account.boost 'ink' 11
    $gift.Child.Foreground = Get-Brush '#1d1300'
    $gift.Child.FontWeight = 'SemiBold'
    [System.Windows.Controls.DockPanel]::SetDock($gift, 'Left')
    $null = $panel.Children.Add($gift)
  }
  $null = $panel.Children.Add((New-Object System.Windows.Controls.Border)) # takes the rest
  $panel
}

# collapsed: the total on the left, the short window on the right
function New-Pair($cells) {
  $grid = New-Object System.Windows.Controls.Grid
  $grid.Margin = New-Object System.Windows.Thickness(0, 1, 0, 0)
  foreach ($gap in $false, $true, $false) {
    $column = New-Object System.Windows.Controls.ColumnDefinition
    $unit = [System.Windows.GridUnitType]::Star
    $width = 1
    if ($gap) { $unit = [System.Windows.GridUnitType]::Pixel; $width = 12 }
    $column.Width = New-Object System.Windows.GridLength($width, $unit)
    $grid.ColumnDefinitions.Add($column)
  }
  $at = 0
  foreach ($cell in @($cells)) {
    $half = New-Object System.Windows.Controls.StackPanel
    $null = $half.Children.Add((New-Line $cell.label $cell.value $cell.level 12 $cell.mark))
    if ($null -ne $cell.bar) { $null = $half.Children.Add((New-Bar $cell.bar $cell.level $cell.pace 5)) }
    elseif ($cell.sub -and @($cells | Where-Object { $null -ne $_.bar }).Count) { # keeps both second lines level
      $room = New-Bar 0 'ok' $null 5
      $room.Visibility = 'Hidden'
      $null = $half.Children.Add($room)
    }
    if ($cell.sub) { $null = $half.Children.Add((New-Text $cell.sub 'ink2' 12)) }
    [System.Windows.Controls.Grid]::SetColumn($half, $at)
    $null = $grid.Children.Add($half)
    $at += 2
  }
  $grid
}

# a few numbers side by side: periods across, what is counted down
function New-Table($table) {
  $grid = New-Object System.Windows.Controls.Grid
  foreach ($share in @(0.6) + @($table.head | ForEach-Object { 1 })) {
    $column = New-Object System.Windows.Controls.ColumnDefinition
    $column.Width = New-Object System.Windows.GridLength($share, [System.Windows.GridUnitType]::Star)
    $grid.ColumnDefinitions.Add($column)
  }
  $lines = @(@{ label = $table.corner; values = $table.head; head = $true }) + @($table.lines)
  for ($y = 0; $y -lt $lines.Count; $y++) {
    $grid.RowDefinitions.Add((New-Object System.Windows.Controls.RowDefinition))
    $line = $lines[$y]
    $label = New-Text $line.label $(if ($line.head) { 'ink2' } else { 'ink' }) 12
    [System.Windows.Controls.Grid]::SetRow($label, $y)
    $null = $grid.Children.Add($label)
    $x = 0
    foreach ($value in @($line.values)) {
      $x++
      $cell = New-Text $value 'ink' 12 'Bold'
      if ($line.head -or $value -eq [string][char]0x2014) { $cell = New-Text $value 'ink2' 12 }
      $cell.HorizontalAlignment = 'Right'
      [System.Windows.Controls.Grid]::SetRow($cell, $y)
      [System.Windows.Controls.Grid]::SetColumn($cell, $x)
      $null = $grid.Children.Add($cell)
    }
  }
  $grid
}

# an announced extra reset: a gold frame with a countdown that runs by itself
$script:counts = @()
function New-News($news, $open) {
  $gold = '#ffc53d'
  $back = (Get-Brush $gold).Clone()
  $back.Opacity = 0.16
  $frame = New-Object System.Windows.Controls.Border
  $frame.CornerRadius = New-Object System.Windows.CornerRadius([math]::Min(6, $pal.radius))
  $frame.BorderBrush = Get-Brush $gold
  $frame.BorderThickness = New-Object System.Windows.Thickness(1.5)
  $frame.Background = $back
  $frame.Padding = New-Object System.Windows.Thickness(6, 3, 6, 4)
  $frame.Margin = New-Object System.Windows.Thickness(0, 4, 0, 2)
  $stack = New-Object System.Windows.Controls.StackPanel
  $line = New-Object System.Windows.Controls.DockPanel

  $chip = New-Object System.Windows.Controls.Border
  $chip.CornerRadius = New-Object System.Windows.CornerRadius($pal.chip)
  $chip.Background = Get-Brush $gold
  $chip.Padding = New-Object System.Windows.Thickness(5, 1, 5, 2)
  $chip.VerticalAlignment = 'Center'
  $name = New-Text $news.name 'ink' 11
  $name.Foreground = Get-Brush '#1d1300'
  $name.FontWeight = 'SemiBold'
  $chip.Child = $name
  [System.Windows.Controls.DockPanel]::SetDock($chip, 'Left')
  $null = $line.Children.Add($chip)
  $time = New-Text '' 'ink' 14 'Bold'
  $time.Margin = New-Object System.Windows.Thickness(6, 0, 0, 0)
  $time.VerticalAlignment = 'Center'
  [System.Windows.Controls.DockPanel]::SetDock($time, 'Right')
  $null = $line.Children.Add($time)
  $lead = New-Text '' 'ink' 12
  $lead.HorizontalAlignment = 'Right'
  $lead.VerticalAlignment = 'Center'
  $lead.Margin = New-Object System.Windows.Thickness(6, 0, 0, 0)
  $null = $line.Children.Add($lead)
  $null = $stack.Children.Add($line)
  if ($news.steps) { $script:counts += @{ news = $news; name = $name; lead = $lead; time = $time } }

  $when = New-Text $news.when 'ink' 12
  $when.Margin = New-Object System.Windows.Thickness(0, 2, 0, 0)
  $null = $stack.Children.Add($when)
  if ($open -and $news.said) { $null = $stack.Children.Add((New-Text $news.said 'ink2' 12)) }
  $frame.Child = $stack
  $frame
}

# the same rules as countNow in web/format.js
function Step-Counts {
  $now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
  foreach ($count in $script:counts) {
    $step = @($count.news.steps | Where-Object { $_.at -gt $now })[0]
    if ($step) {
      $left = [TimeSpan]::FromSeconds([math]::Ceiling(($step.at - $now) / 1000))
      $time = $left.ToString('hh\:mm\:ss')
      if ($left.Days) { $time = "$($left.Days) $($count.news.day) $time" }
      $count.name.Text = [string]$step.name
      $count.lead.Text = [string]$step.lead
      $count.time.Text = $time
    } else {
      $count.name.Text = [string]$count.news.end.name
      $count.lead.Text = [string]$count.news.end.text
      $count.time.Text = ''
    }
  }
}
$countTimer = New-Object System.Windows.Threading.DispatcherTimer
$countTimer.Interval = [TimeSpan]::FromMilliseconds(500)
$countTimer.Add_Tick({ try { if ($window.IsVisible) { Step-Counts } } catch { Write-Log $_ } })

# ---------- just refreshed ----------
# every account appears as soon as its own answer is in: a light runs over it and its bars move from the old length to the new
$shineMs = 1300
function New-Motion($from, $to, $ms, $gone) {
  $motion = New-Object System.Windows.Media.Animation.DoubleAnimation($from, $to, (New-Object System.Windows.Duration([TimeSpan]::FromMilliseconds($ms))))
  $motion.BeginTime = [TimeSpan]::FromMilliseconds(-$gone) # drawn again halfway: goes on from there
  [System.Windows.Media.Animation.Timeline]::SetDesiredFrameRate($motion, 30)
  $motion
}
function Start-Shine($entry, $account) {
  $gone = ((Get-Date) - $entry.since).TotalMilliseconds
  if ($gone -ge $shineMs) { return }
  $color = [System.Windows.Media.ColorConverter]::ConvertFromString('#f2a600')
  if ($account.color) { $color = [System.Windows.Media.ColorConverter]::ConvertFromString([string]$account.color) }
  $fade = { param($alpha) [System.Windows.Media.Color]::FromArgb($alpha, $color.R, $color.G, $color.B) }
  $stops = New-Object System.Windows.Media.GradientStopCollection
  foreach ($stop in @(0.3, 0), @(0.46, 90), @(0.54, 90), @(0.7, 0)) { $stops.Add((New-Object System.Windows.Media.GradientStop((& $fade $stop[1]), $stop[0]))) }
  $stops.Insert(2, (New-Object System.Windows.Media.GradientStop([System.Windows.Media.Color]::FromArgb(90, 255, 255, 255), 0.5)))
  $band = New-Object System.Windows.Media.LinearGradientBrush($stops, (New-Object System.Windows.Point(0, 0)), (New-Object System.Windows.Point(1, 0.15)))
  $slide = New-Object System.Windows.Media.TranslateTransform
  $band.RelativeTransform = $slide
  $light = New-Object System.Windows.Controls.Border
  $light.CornerRadius = $entry.box.CornerRadius
  $light.BorderBrush = New-Object System.Windows.Media.SolidColorBrush($color)
  $light.BorderThickness = New-Object System.Windows.Thickness(1)
  $light.Background = $band
  $light.Margin = New-Object System.Windows.Thickness(-6, -2, -6, -3) # over the padding of the box
  $light.IsHitTestVisible = $false
  $light.Opacity = 0
  $stack = $entry.box.Child
  $entry.box.Child = $null
  $layers = New-Object System.Windows.Controls.Grid
  $null = $layers.Children.Add($stack)
  $null = $layers.Children.Add($light)
  $entry.box.Child = $layers
  $slide.BeginAnimation([System.Windows.Media.TranslateTransform]::XProperty, (New-Motion -0.8 0.8 900 $gone))
  $glow = New-Object System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames
  foreach ($key in @(0, 0), @(200, 1), @(700, 1), @($shineMs, 0)) {
    $null = $glow.KeyFrames.Add((New-Object System.Windows.Media.Animation.LinearDoubleKeyFrame($key[1], [System.Windows.Media.Animation.KeyTime]::FromTimeSpan([TimeSpan]::FromMilliseconds($key[0])))))
  }
  $glow.BeginTime = [TimeSpan]::FromMilliseconds(-$gone)
  [System.Windows.Media.Animation.Timeline]::SetDesiredFrameRate($glow, 30)
  $light.BeginAnimation([System.Windows.UIElement]::OpacityProperty, $glow)
  if (@($entry.old).Count -ne $entry.bars.Count) { return } # opened or closed meanwhile: other bars
  for ($i = 0; $i -lt $entry.bars.Count; $i++) {
    $bar = $entry.bars[$i]
    if ($bar.percent -le 0 -or $entry.old[$i] -eq $bar.percent) { continue }
    $grow = New-Object System.Windows.Media.ScaleTransform
    $bar.pill.RenderTransform = $grow
    $motion = New-Motion ($entry.old[$i] / $bar.percent) 1 800 $gone
    $motion.EasingFunction = New-Object System.Windows.Media.Animation.CubicEase # fast first, then slower
    $grow.BeginAnimation([System.Windows.Media.ScaleTransform]::ScaleXProperty, $motion)
  }
}

# only the accounts whose content changed are drawn again; the others stay as they are
$script:entries = @{}
function Sync-Accounts($m) {
  $look = ConvertTo-Json -InputObject $pal -Compress -Depth 6
  $before = $script:entries
  $script:entries = @{}
  $keep = @()
  foreach ($account in @($m.accounts)) {
    $id = [string]$account.id
    $flop = $script:flops[$id]
    $signature = $look + [bool]$prefs.expanded[$id] + $flop.text + $flop.detail + (ConvertTo-Json -InputObject $account -Compress -Depth 10)
    $was = $before[$id]
    if ($was -and $was.signature -eq $signature) { $entry = $was }
    else {
      $script:counts = @()
      $script:bars = @()
      $entry = @{ signature = $signature; at = $account.at; box = (New-Account $account); counts = $script:counts; bars = $script:bars; since = [datetime]::MinValue; old = @() }
      if ($was) {
        $entry.since = $was.since
        $entry.old = $was.old
        $age = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - [double]$account.at
        if ($account.at -and $account.at -ne $was.at -and $age -lt 10000) { $entry.since = Get-Date; $entry.old = @($was.bars | ForEach-Object { $_.percent }) }
        if ($window.IsVisible) { Start-Shine $entry $account }
      }
    }
    $script:entries[$id] = $entry
    $keep += $entry
  }
  $list = $ui.List.Children
  for ($i = $list.Count - 1; $i -ge 0; $i--) { if (-not @($keep | Where-Object { $_.box -eq $list[$i] }).Count) { $list.RemoveAt($i) } }
  for ($i = 0; $i -lt $keep.Count; $i++) {
    if ($i -lt $list.Count -and $list[$i] -eq $keep[$i].box) { continue }
    if ($list.Contains($keep[$i].box)) { $list.Remove($keep[$i].box) }
    $list.Insert($i, $keep[$i].box)
  }
  $script:counts = @($keep | ForEach-Object { $_.counts } | Where-Object { $_ })
}

$script:barColor = ''
$script:bars = @()
function New-Account($account) {
  $script:barColor = [string]$account.barColor
  $box = New-Object System.Windows.Controls.Border
  $box.Padding = New-Object System.Windows.Thickness(6, 2, 6, 3)
  $box.CornerRadius = New-Object System.Windows.CornerRadius([math]::Min(8, $pal.radius))
  $box.Background = [System.Windows.Media.Brushes]::Transparent
  $box.Cursor = [System.Windows.Input.Cursors]::Hand
  $box.Tag = [string]$account.id
  $box.Add_MouseEnter({ param($s) $s.Background = Get-Brush $script:pal.hover })
  $box.Add_MouseLeave({ param($s) $s.Background = [System.Windows.Media.Brushes]::Transparent })

  $stack = New-Object System.Windows.Controls.StackPanel
  $open = [bool]$prefs.expanded[[string]$account.id]
  if ($open) { # a balance stays in the first line, everything else is in the rows
    $tone = 'ok'
    if ($account.openValue) { $tone = $account.level }
    $null = $stack.Children.Add((New-Head $account ([string]$account.openValue) $tone))
  } elseif ($account.pair) {
    $null = $stack.Children.Add((New-Head $account ([string]$account.aside) 'ok' $account.when $true))
    $null = $stack.Children.Add((New-Pair $account.pair))
    if ($account.extra) { $null = $stack.Children.Add((New-Text $account.extra 'warn' 12)) }
  } else {
    $null = $stack.Children.Add((New-Head $account $account.value $account.level $account.when))
    if ($null -ne $account.bar) { $null = $stack.Children.Add((New-Bar $account.bar $account.level $account.pace 5)) }
    if ($account.sub) { $null = $stack.Children.Add((New-Text $account.sub 'ink2' 12)) }
  }
  if ($account.news) { $null = $stack.Children.Add((New-News $account.news $open)) } # an extra reset is coming
  $hints = @($account.note)
  if ($open) { $hints += $account.age } # how old the data is: only when opened
  foreach ($hint in @($hints | Where-Object { $_ })) {
    $note = New-Text $hint 'warn' 12
    $note.TextWrapping = 'Wrap'
    $null = $stack.Children.Add($note)
  }
  if ($open) {
    foreach ($row in @($account.rows)) {
      $inner = New-Object System.Windows.Controls.StackPanel
      $inner.Margin = New-Object System.Windows.Thickness(14, 2, 0, 0)
      $null = $stack.Children.Add($inner)
      if ($row.pair) { $null = $inner.Children.Add((New-Pair $row.pair)); continue }
      if ($row.table) { $null = $inner.Children.Add((New-Table $row.table)); continue }
      $null = $inner.Children.Add((New-Line $row.label $row.value $row.level 12 $row.mark))
      if ($null -ne $row.bar) { $null = $inner.Children.Add((New-Bar $row.bar $row.level $row.pace 4)) }
      if ($row.sub) { $null = $inner.Children.Add((New-Text $row.sub 'ink2' 12)) }
    }
  }
  $box.Child = $stack
  $box
}

# ---------- tray ----------
# one icon: the picture, with a small pink "UP" and an arrow in its upper right corner
Add-Type -Namespace Koukoumi -Name Native -MemberDefinition '[System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool DestroyIcon(System.IntPtr handle);'
$iconSize = [System.Windows.Forms.SystemInformation]::SmallIconSize.Width

# At 16 pixels only letters drawn dot by dot stay readable: p pink, w white, y yellow, . nothing
$badge = @(
  'pppppppppppypp'
  'pwpwpwwwppyyyp'
  'pwpwpwpwpypypy'
  'pwpwpwwwpppypp'
  'pwwwpwppp.pyp.'
  'ppppppp...ppp.'
)
$badgeColors = @{ p = '#F04882'; w = '#FFFFFF'; y = '#FFDD57' }

function New-TrayBitmap($size) {
  $canvas = New-Object System.Drawing.Bitmap($size, $size)
  $g = [System.Drawing.Graphics]::FromImage($canvas)
  $g.InterpolationMode = 'HighQualityBicubic'
  $g.PixelOffsetMode = 'HighQuality'
  $face = [int][math]::Round($size * 0.875)
  $top = $size - $face
  if ($IconPath -and (Test-Path -LiteralPath $IconPath)) {
    $art = New-Object System.Drawing.Bitmap($IconPath)
    $g.DrawImage($art, 0, $top, $face, $face)
    $art.Dispose()
  } else { $g.FillEllipse([System.Drawing.Brushes]::DodgerBlue, 0, $top, $face, $face) }
  $g.PixelOffsetMode = 'None'
  $dot = [int][math]::Max(1, [math]::Floor($size / 16))
  $left = $size - $badge[0].Length * $dot
  for ($row = 0; $row -lt $badge.Count; $row++) {
    for ($column = 0; $column -lt $badge[$row].Length; $column++) {
      $key = [string]$badge[$row][$column]
      if ($key -eq '.') { continue }
      $brush = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml($badgeColors[$key]))
      $g.FillRectangle($brush, $left + $column * $dot, $row * $dot, $dot, $dot)
      $brush.Dispose()
    }
  }
  $g.Dispose()
  $canvas
}

# puts a picture on a tray icon and lets go of the one it had
function Set-Art($icon, $canvas) {
  $handle = $canvas.GetHicon()
  $icon.Icon = [System.Drawing.Icon]::FromHandle($handle)
  if ($icon.Tag) { [void][Koukoumi.Native]::DestroyIcon($icon.Tag) }
  $icon.Tag = $handle
  $canvas.Dispose()
}

# Windows takes 127 characters, but the .NET property refuses more than 63: set the field behind it
function Set-TrayText($text, $icon = $tray) {
  if ($text.Length -gt 127) { $text = $text.Substring(0, 127) }
  if ($text -ceq $icon.Text) { return }
  if ($text.Length -lt 64) { $icon.Text = $text; return }
  try {
    $flags = [System.Reflection.BindingFlags]'NonPublic,Instance'
    $type = [System.Windows.Forms.NotifyIcon]
    $type.GetField('text', $flags).SetValue($icon, [string]$text)
    if ($type.GetField('added', $flags).GetValue($icon)) { $null = $type.GetMethod('UpdateIcon', $flags).Invoke($icon, [object[]]@($true)) }
  } catch { Write-Log $_; $icon.Text = $text.Substring(0, 62) + [char]0x2026 }
}

$tray = New-Object System.Windows.Forms.NotifyIcon
Set-Art $tray (New-TrayBitmap $iconSize)

# ---------- window placement ----------
$graphics = [System.Drawing.Graphics]::FromHwnd([IntPtr]::Zero)
$systemScale = $graphics.DpiX / 96
$graphics.Dispose()
function Get-Scale {
  $source = [System.Windows.PresentationSource]::FromVisual($window)
  if ($source) { return $source.CompositionTarget.TransformToDevice.M11 }
  $systemScale
}

# the window has an empty margin (8 units, zoomed) for the shadow: this much of it goes past the edge of the screen
function Get-Rim { 8 * $prefs.zoom - 4 }

$script:owed = @(0.0, 0.0)

# a new size from the settings page: the side nearer to the edge of the screen stays where it is
function Set-Zoom($percent) {
  $next = [math]::Min([double]2, [math]::Max([double]0.7, [double]$percent / 100)) # [double]2: with a plain 2 it rounds
  if ($next -eq $prefs.zoom) { return }
  $grown = $next - $prefs.zoom
  $area = Get-WorkArea
  $left = -8 * $grown
  if (($window.Left + $window.Width / 2) -gt (($area.left + $area.right) / 2)) { $left = -272 * $grown }
  $prefs.zoom = $next
  if ($Snapshot) { Set-Stage; return }
  [Koukoumi.Magnet]::Gap = Get-Rim
  $up = -8 * $grown
  if ($script:anchorBottom) { $up = 8 * $grown }
  # The window can only stand on whole pixels: what was rounded off is added the next time, so many small steps end up
  # where one big one would. Moved before it is resized, or the check in SizeChanged would push it back.
  $dots = Get-Scale
  $x = $window.Left + $left + $script:owed[0]
  $y = $window.Top + $up + $script:owed[1]
  $window.Left = [math]::Round($x * $dots) / $dots
  $window.Top = [math]::Round($y * $dots) / $dots
  $script:owed = @(($x - [math]::Round($x * $dots) / $dots), ($y - [math]::Round($y * $dots) / $dots))
  Set-Stage
  if ($null -ne $prefs.left) {
    $prefs.left += $left
    if ($null -ne $prefs.bottom) { $prefs.bottom += 8 * $grown } else { $prefs.top += $up }
  }
  Save-Prefs
}

# home: the lower right corner of the main screen
function Move-Home {
  $scale = Get-Scale
  $area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
  $window.Left = $area.Right / $scale - $window.Width + (Get-Rim)
  $window.Top = $area.Bottom / $scale - $window.ActualHeight + (Get-Rim)
  $script:anchorBottom = $true
}

# Only the user moves it for good. In the lower half it grows upwards, so what is remembered there is its lower edge.
function Save-Place {
  $prefs.left = $window.Left
  $prefs.top = $window.Top
  $prefs.bottom = $null
  if ($script:anchorBottom) { $prefs.bottom = $window.Top + $window.ActualHeight }
  Save-Prefs
}
function Restore-Place {
  if ($null -eq $prefs.left -or $null -eq $prefs.top) { Move-Home; return }
  $window.Left = $prefs.left
  $window.Top = $prefs.top
  if ($null -ne $prefs.bottom) { $window.Top = $prefs.bottom - $window.ActualHeight }
  Move-IntoView $false # its screen may be gone: the nearest one then, without forgetting the place
  if ($null -ne $prefs.bottom) { $script:anchorBottom = $true }
}

# work area (in window units) of the screen the widget is on, or the nearest one
function Get-WorkArea {
  $scale = Get-Scale
  $point = New-Object System.Drawing.Point([int](($window.Left + $window.Width / 2) * $scale), [int](($window.Top + 40) * $scale))
  $area = [System.Windows.Forms.Screen]::FromPoint($point).WorkingArea
  @{ left = $area.Left / $scale; top = $area.Top / $scale; right = $area.Right / $scale; bottom = $area.Bottom / $scale }
}

function Move-IntoView($snap) {
  $area = Get-WorkArea
  $rim = Get-Rim
  $reach = 0
  if ($snap) { $reach = 18 }
  $minLeft = $area.left - $rim
  $maxLeft = $area.right - $window.Width + $rim
  $minTop = $area.top - $rim
  $maxTop = $area.bottom - $window.ActualHeight + $rim
  if ($window.Left -lt $minLeft + $reach) { $window.Left = $minLeft }
  elseif ($window.Left -gt $maxLeft - $reach) { $window.Left = $maxLeft }
  if ($window.Top -gt $maxTop - $reach) { $window.Top = $maxTop }
  if ($window.Top -lt $minTop + $reach) { $window.Top = $minTop }
  $script:anchorBottom = ($window.Top + $window.ActualHeight / 2) -gt (($area.top + $area.bottom) / 2)
}

$script:anchorBottom = $false
[Koukoumi.Magnet]::Gap = Get-Rim
Restore-Place
$script:shown = $false
$script:model = $null
$script:signature = ''
$script:idle = 0.95

function Show-Window {
  $window.Show()
  if (-not $script:shown) {
    # the launcher hides the first window of this process: show it a second time
    $window.Hide()
    $window.Show()
    $script:shown = $true
  }
  Restore-Place
  Show-OnTop
}

# in front of the other windows, without taking the keyboard from the one in use
function Show-OnTop {
  $window.Topmost = $true
  $window.Topmost = [bool]$script:model.topmost
  Sync-Veil
}
function Test-InView {
  $window.IsVisible -and [Koukoumi.MainWindow]::InView((New-Object System.Windows.Interop.WindowInteropHelper($window)).Handle)
}

# the service decides what is on; this makes the screen match it
function Sync-Shown {
  $m = $script:model
  $tray.Visible = [bool]$m.tray
  try { Sync-Strip } catch { Write-Log $_ }
  if (-not $m.window) {
    if ($window.IsVisible) { $window.Hide() }
    return
  }
  if (-not $window.IsVisible) { Show-Window }
  if ([long]$m.recall -gt $prefs.recall) {
    $prefs.recall = [long]$m.recall
    Move-Home
    Save-Place
    Show-OnTop
  }
}

function Set-WindowShown($shown) {
  if ($poller -and $poller.IsBusy) { $poller.CancelAsync() } # an answer already on its way must not undo this
  $script:model.window = [bool]$shown
  Sync-Shown
  Send-Api '/api/settings' @{ widget = @{ window = [bool]$shown } }
}

function Set-Topmost($on) {
  if ($poller -and $poller.IsBusy) { $poller.CancelAsync() }
  $script:model.topmost = [bool]$on
  Update-View $true
  Send-Api '/api/settings' @{ widget = @{ topmost = [bool]$on } }
}

function Set-TrayShown($shown) {
  if ($poller -and $poller.IsBusy) { $poller.CancelAsync() }
  $script:model.tray = [bool]$shown
  Sync-Shown
  Send-Api '/api/settings' @{ widget = @{ tray = [bool]$shown } }
}

function Set-StripShown($shown) {
  if ($poller -and $poller.IsBusy) { $poller.CancelAsync() }
  $script:model.strip.show = [bool]$shown
  Sync-Shown
  Send-Api '/api/settings' @{ widget = @{ strip = [bool]$shown } }
}

# refreshes that failed, kept here for ten seconds from when they were first seen
$script:flops = @{}
$flopTimer = New-Object System.Windows.Threading.DispatcherTimer
$flopTimer.Interval = [TimeSpan]::FromMilliseconds(500)
$flopTimer.Add_Tick({ Update-View $false })
$script:flopSeen = @{}
function Sync-Flops($m) {
  foreach ($account in @($m.accounts)) {
    $id = [string]$account.id
    if ($account.flopOver) { $script:flops.Remove($id); continue }
    if (-not $account.flop -or $script:flopSeen[$id] -eq $account.flop.at) { continue }
    $script:flopSeen[$id] = $account.flop.at
    $script:flops[$id] = @{ text = $account.flop.text; detail = $account.flop.detail; until = (Get-Date).AddSeconds(10) }
  }
  foreach ($id in @($script:flops.Keys)) { if ($script:flops[$id].until -le (Get-Date)) { $script:flops.Remove($id) } }
  if ($script:flops.Count) { $flopTimer.Start() } else { $flopTimer.Stop() }
}

# pointing at it makes the text and the bars clear; the background stays as see-through as it was set
function Set-Clarity {
  $ui.Back.Opacity = $script:idle
  $ui.Body.Opacity = $script:idle
  if ($window.IsMouseOver) { $ui.Body.Opacity = 1 }
}

function Update-View($force) {
  $m = $script:model
  if (-not $m) { return }
  Sync-Flops $m
  $signature = (ConvertTo-Json -InputObject $m -Compress -Depth 10) + (ConvertTo-Json -InputObject $prefs.expanded -Compress) + (@($script:flops.Keys | Sort-Object) -join ',')
  if (-not $force -and $signature -eq $script:signature) { return }
  $script:signature = $signature
  if ($m.zoom) { Set-Zoom $m.zoom }
  $script:pal = Get-Look $m
  Set-Skin
  $ui.Title.Text = [string]$m.title
  $ui.Title.Foreground = Get-Brush $pal.ink
  $ui.When.Text = Get-Fitted $m.when # when all accounts were last refreshed
  $ui.When.Foreground = Get-Brush $pal.ink2
  $ui.When.Measure((New-Object System.Windows.Size(200, 40)))
  $ui.Title.MaxWidth = 143 - $ui.When.DesiredSize.Width # a long title is cut, the time is not
  $ui.Refresh.ToolTip = [string]$m.labels.refresh
  $window.Topmost = [bool]$m.topmost
  # a grey outline when it can be covered, filled with the text colour (white on dark) when it stays on top
  $tone = 'ink2'
  $ui.PinMark.Fill = $null
  if ($m.topmost) { $tone = 'ink'; $ui.PinMark.Fill = Get-Brush $pal.ink }
  $ui.PinMark.Stroke = Get-Brush $pal[$tone]
  $ui.Pin.ToolTip = [string]$m.labels.topmost
  $script:idle = [math]::Max(0.4, [double]$m.opacity / 100)
  $edge = $ui.Card.BorderBrush.Clone()
  $edge.Opacity = $script:idle
  $ui.Card.BorderBrush = $edge
  Set-Clarity
  Sync-Accounts $m
  $anyOpen = $false
  foreach ($account in @($m.accounts)) { if ($prefs.expanded[[string]$account.id]) { $anyOpen = $true } }
  $countTimer.IsEnabled = $script:counts.Count -gt 0
  Step-Counts
  $script:anyOpen = $anyOpen
  $ui.FoldMark.Data = $foldMarks[$anyOpen]
  Set-TrayText ([string]$m.tooltip)
  if (-not $Snapshot) { Sync-Veil }
}

# ---------- blur behind ----------
$script:veil = $null
$script:veilBlur = 0
function Sync-Veil {
  if (-not $script:pal -or -not $pal.blur -or -not $window.IsVisible) {
    if ($script:veil -and $script:veil.Visible) { $script:veil.Hide() }
    return
  }
  if (-not $script:veil) {
    $script:veil = New-Object Koukoumi.VeilForm
  }
  $isNew = -not $script:veil.Visible
  if ($isNew) { $script:veil.Show() }
  $handle = $script:veil.Handle
  if ($isNew -or $script:veilBlur -ne $pal.blur) {
    [Koukoumi.Veil]::Prepare($handle)
    [Koukoumi.Veil]::Blur($handle, [int]$pal.blur)
    $script:veilBlur = $pal.blur
  }
  $dots = [System.Windows.PresentationSource]::FromVisual($window).CompositionTarget.TransformToDevice.M11
  [Koukoumi.Veil]::Follow($handle, (New-Object System.Windows.Interop.WindowInteropHelper($window)).Handle, (8 * $prefs.zoom * $dots), ($pal.radius * $prefs.zoom * $dots), $dots)
}

# new alerts only, several at once become one balloon
function Show-Alerts($m) {
  if (-not $m.tray) { return } # the web page notifies instead
  $fresh = @(@($m.alerts) | Where-Object { $_ -and -not $prefs.notified.ContainsKey([string]$_.key) })
  if (-not $fresh.Count) { return }
  foreach ($alert in $fresh) { $prefs.notified[[string]$alert.key] = [DateTimeOffset]::Now.ToUnixTimeSeconds() }
  $title = [string]$fresh[0].title
  $body = [string]$fresh[0].body
  if ($fresh.Count -gt 1) {
    $title = [string]$m.labels.alerts
    $body = (@($fresh | ForEach-Object { '{0}: {1}' -f $_.title, $_.body }) -join [Environment]::NewLine)
    if ($body.Length -gt 250) { $body = $body.Substring(0, 250) }
  }
  $tray.ShowBalloonTip(8000, $title, $body, 'None')
  Save-Prefs
}

function Set-AllExpanded($open) {
  foreach ($account in @($script:model.accounts)) { $prefs.expanded[[string]$account.id] = [bool]$open }
  Update-View $true
  Save-Prefs
}

function Stop-Widget {
  $tray.Visible = $false
  $tray.Dispose()
  if ($script:stripReady) { Hide-StripTip; [Koukoumi.Strip]::Hide() }
  $menuHost.Dispose() # before PowerShell goes away: its hook is a script
  $window.Close()
  [System.Windows.Threading.Dispatcher]::CurrentDispatcher.InvokeShutdown()
}

# ---------- account order ----------
function Get-AccountIndex($id) {
  $list = @($script:model.accounts)
  for ($i = 0; $i -lt $list.Count; $i++) { if ([string]$list[$i].id -eq $id) { return $i } }
  -1
}

# swap with the neighbour on screen; the service keeps the order for the web page too
function Move-Account($id, $step) {
  $list = @($script:model.accounts)
  $i = Get-AccountIndex $id
  $j = $i + $step
  if ($i -lt 0 -or $j -lt 0 -or $j -ge $list.Count) { return }
  if ($poller -and $poller.IsBusy) { $poller.CancelAsync() }
  $other = [string]$list[$j].id
  $list[$i], $list[$j] = $list[$j], $list[$i]
  $script:model.accounts = $list
  Update-View $true
  Send-Api "/api/accounts/$id" @{ moveTo = $other } 'PATCH'
}

# ---------- main page ----------
# bring the page that is already open to the front; open one only when there is none
$script:openedAt = [datetime]::MinValue
$openTimer = New-Object System.Windows.Threading.DispatcherTimer
$openTimer.Interval = [TimeSpan]::FromMilliseconds(200)
$openTimer.Add_Tick({
  try {
    $found = Find-MainWindow $script:model.pageTitle
    if ($found -ne [IntPtr]::Zero) { $openTimer.Stop(); Show-Foreground $found }
    elseif (((Get-Date) - $script:openedAt).TotalSeconds -gt 8) { $openTimer.Stop() }
  } catch { $openTimer.Stop(); Write-Log $_ }
})

function Open-Main($tab) {
  $body = @{}
  if ($tab) { $body.tab = $tab }
  $found = Find-MainWindow $script:model.pageTitle
  if ($found -ne [IntPtr]::Zero) {
    if ($tab) { $body.window = $false; Send-Api '/api/open' $body } # the open page switches to that tab
    Show-Foreground $found
    return
  }
  if (((Get-Date) - $script:openedAt).TotalSeconds -lt 8) { return } # one is already on its way
  $script:openedAt = Get-Date
  [void][Koukoumi.MainWindow]::AllowSetForegroundWindow(-1) # let the browser come to the front itself
  Send-Api '/api/open' $body
  $openTimer.Start() # and make sure of it once the window exists
}

# double click on the tray: closes the page when it is in view, otherwise opens it or brings it forward
function Switch-Main {
  $found = Find-MainWindow $script:model.pageTitle
  if ($found -ne [IntPtr]::Zero -and [Koukoumi.MainWindow]::InView($found) -and [Koukoumi.MainWindow]::Close($script:model.pageTitle) -gt 0) {
    $openTimer.Stop()
    $script:openedAt = [datetime]::MinValue
    return
  }
  Open-Main ''
}

# ---------- menus ----------
function Get-MenuItems($row) {
  $m = $script:model
  if (-not $m) { return }
  if ($row) { # right click on an account: its own entries first
    $i = Get-AccountIndex $row
    $count = @($m.accounts).Count
    $name = ''
    if ($i -ge 0) { $name = [string]@($m.accounts)[$i].name }
    if ($i -gt 0) { @{ id = "up:$row"; text = ('{0}: {1}' -f $m.labels.up, $name); icon = 0xE70E } }
    if ($i -ge 0 -and $i -lt $count - 1) { @{ id = "down:$row"; text = ('{0}: {1}' -f $m.labels.down, $name); icon = 0xE70D } }
    if ($i -ge 0 -and $count -gt 1) { @{ id = '-' } }
  }
  @{ id = 'open'; text = $m.labels.open; icon = 0xE8A7 }
  @{ id = 'settings'; text = $m.labels.settings; icon = 0xE713 }
  @{ id = 'refresh'; text = $m.labels.refresh; icon = 0xE72C }
  @{ id = 'home'; text = $m.labels.home; icon = 0xE80F }
  @{ id = '-' }
  @{ id = 'show'; text = $m.labels.show; checked = $m.window }
  @{ id = 'strip'; text = $m.labels.strip; checked = $m.strip.show }
  @{ id = 'tray'; text = $m.labels.tray; checked = $m.tray }
  @{ id = 'topmost'; text = $m.labels.topmost; checked = $m.topmost }
  @{ id = 'expand'; text = $m.labels.expand; checked = $script:anyOpen }
  @{ id = 'autostart'; text = $m.labels.autostart; checked = $m.autostart }
  @{ id = '-' }
  @{ id = 'restart'; text = $m.labels.restart; icon = 0xE777 }
  @{ id = 'quit'; text = $m.labels.quit; icon = 0xE7E8 }
}

# the refresh button turns while the service is asking, at least long enough to be noticed
$script:spinning = $false
$script:spinUntil = [datetime]::MinValue
function Set-Spin($on) {
  if ($on -eq $script:spinning) { return }
  $script:spinning = $on
  $turn = $null
  if ($on) {
    $turn = New-Object System.Windows.Media.Animation.DoubleAnimation(0, 360, (New-Object System.Windows.Duration([TimeSpan]::FromSeconds(1))))
    $turn.RepeatBehavior = [System.Windows.Media.Animation.RepeatBehavior]::Forever
  }
  $ui.RefreshMark.RenderTransform.BeginAnimation([System.Windows.Media.RotateTransform]::AngleProperty, $turn)
}

function Start-Refresh {
  if ($script:spinning) { return }
  $script:spinUntil = (Get-Date).AddSeconds(1)
  Set-Spin $true
  Send-Api '/api/refresh' @{}
}

function Invoke-Menu($id) {
  try {
    if ($id -like 'up:*') { Move-Account $id.Substring(3) -1; return }
    if ($id -like 'down:*') { Move-Account $id.Substring(5) 1; return }
    switch ($id) {
      'open' { Open-Main '' }
      'settings' { Open-Main 'settings' }
      'refresh' { Start-Refresh }
      'home' {
        if (-not $script:model.window) { Set-WindowShown $true }
        Move-Home
        Save-Place
        Show-OnTop
      }
      'show' { Set-WindowShown (-not $script:model.window) }
      'tray' { Set-TrayShown (-not $script:model.tray) }
      'strip' { Set-StripShown (-not $script:model.strip.show) }
      'topmost' { Set-Topmost (-not $script:model.topmost) }
      'expand' { Set-AllExpanded (-not $script:anyOpen) }
      'autostart' { Send-Api '/api/autostart' @{ enabled = (-not $script:model.autostart) } }
      'restart' { Send-Api '/api/restart' @{} } # the poll below sees the service leaving and closes this widget
      'quit' { Send-Api '/api/quit' @{}; Close-MainWindow $script:model.pageTitle; Stop-Widget }
    }
  } catch { Write-Log $_ }
}

# one menu for the widget and the tray, drawn like the widget itself
$menuXaml = @'
<ContextMenu xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             FontFamily="Segoe UI, Microsoft YaHei UI" FontSize="12" Foreground="%ink%" TextOptions.TextFormattingMode="Display" UseLayoutRounding="True" MinWidth="180">
  <ContextMenu.Resources>
    <Style TargetType="MenuItem">
      <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="MenuItem">
        <Border x:Name="Back" Height="28" CornerRadius="6" Padding="8,0,14,0" Background="Transparent">
          <DockPanel>
            <Grid Width="24">
              <ContentPresenter ContentSource="Icon" TextElement.FontFamily="Segoe MDL2 Assets" TextElement.Foreground="%ink2%" VerticalAlignment="Center"/>
              <TextBlock x:Name="Check" Text="&#xE73E;" FontFamily="Segoe MDL2 Assets" Foreground="%ok%" VerticalAlignment="Center" Visibility="Hidden"/>
            </Grid>
            <ContentPresenter ContentSource="Header" VerticalAlignment="Center"/>
          </DockPanel>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property="IsHighlighted" Value="True"><Setter TargetName="Back" Property="Background" Value="%hover%"/></Trigger>
          <Trigger Property="IsChecked" Value="True"><Setter TargetName="Check" Property="Visibility" Value="Visible"/></Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
    <Style x:Key="{x:Static MenuItem.SeparatorStyleKey}" TargetType="Separator">
      <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Separator">
        <Border Height="1" Margin="8,4" Background="%line%"/>
      </ControlTemplate></Setter.Value></Setter>
    </Style>
  </ContextMenu.Resources>
  <ContextMenu.Template>
    <ControlTemplate TargetType="ContextMenu">
      <Grid Margin="8">
        <Border CornerRadius="10" Background="%card%"><Border.Effect><DropShadowEffect BlurRadius="12" ShadowDepth="2" Direction="270" Opacity="0.3"/></Border.Effect></Border>
        <Border CornerRadius="10" Background="%card%" BorderBrush="%line%" BorderThickness="1" Padding="4"><ItemsPresenter/></Border>
      </Grid>
    </ControlTemplate>
  </ContextMenu.Template>
</ContextMenu>
'@

function New-Menu($row) {
  $look = $menuXaml
  foreach ($name in 'card', 'line', 'ink', 'ink2', 'ok', 'hover') { $look = $look.Replace("%$name%", $pal[$name]) }
  $menu = [System.Windows.Markup.XamlReader]::Parse($look)
  foreach ($entry in Get-MenuItems $row) {
    if ($entry.id -eq '-') { $null = $menu.Items.Add((New-Object System.Windows.Controls.Separator)); continue }
    $item = New-Object System.Windows.Controls.MenuItem
    $item.Header = [string]$entry.text
    $item.IsChecked = [bool]$entry.checked
    if ($entry.icon) { $item.Icon = [string][char]$entry.icon }
    $item.Tag = $entry.id
    $item.Add_Click({ param($clicked) Invoke-Menu $clicked.Tag })
    $null = $menu.Items.Add($item)
  }
  $menu
}

# A menu only notices a click elsewhere while this process has the focus. An invisible window takes it:
# given to the menu itself, the next menu would be closed by the focus moving away from the last one.
$place = New-Object System.Windows.Interop.HwndSourceParameters('KoukoumiMenuHost', 0, 0)
$place.WindowStyle = [int]0x90000000 # popup, visible
$place.ExtendedWindowStyle = 0x80 # tool window, so not in Alt+Tab
$place.PositionX = -32000
$place.PositionY = -32000
$menuHost = New-Object System.Windows.Interop.HwndSource($place)
$script:menu = $null
# screens that go to sleep or are unplugged push windows around: put it back once they have settled
$placeTimer = New-Object System.Windows.Threading.DispatcherTimer
$placeTimer.Interval = [TimeSpan]::FromSeconds(2)
$placeTimer.Add_Tick({ $placeTimer.Stop(); try { if ($window.IsVisible) { Restore-Place } } catch { Write-Log $_ } })
$menuHost.AddHook([System.Windows.Interop.HwndSourceHook]{
  param($handle, $message, $wide, $long, $handled)
  if ($message -eq 0x7E) { $placeTimer.Stop(); $placeTimer.Start() } # WM_DISPLAYCHANGE
  if ($message -eq 0x86 -and $wide -eq [IntPtr]::Zero -and $script:menu) { $script:menu.IsOpen = $false } # WM_NCACTIVATE: lost it
  [IntPtr]::Zero
})
function Show-Menu($row) {
  try {
    if (-not $script:model) { return }
    if ($script:menu) { $script:menu.IsOpen = $false }
    $null = [Koukoumi.MainWindow]::Focus($menuHost.Handle)
    $script:menu = New-Menu $row
    $script:menu.Placement = 'MousePoint'
    $script:menu.IsOpen = $true
  } catch { Write-Log $_ }
}

# one click shows or hides the widget, a double click opens or closes the main page: the single click
# waits out the double click time before it acts. What is open but covered comes to the front instead.
$clickTimer = New-Object System.Windows.Threading.DispatcherTimer
$clickTimer.Interval = [TimeSpan]::FromMilliseconds([System.Windows.Forms.SystemInformation]::DoubleClickTime)
$script:doubleAt = [datetime]::MinValue
$clickTimer.Add_Tick({
  $clickTimer.Stop()
  try {
    if (-not $script:model) { return }
    if ($script:model.window -and -not $script:model.topmost -and -not (Test-InView)) { Show-OnTop; return }
    Set-WindowShown (-not $script:model.window)
  } catch { Write-Log $_ }
})
function Connect-Tray($icon) {
  $icon.Add_MouseUp({ param($s, $e) if ($e.Button -eq 'Right') { Show-Menu '' } })
  $icon.Add_MouseClick({ param($s, $e) if ($e.Button -eq 'Left') { Invoke-TrayClick } })
  $icon.Add_MouseDoubleClick({ param($s, $e) if ($e.Button -eq 'Left') { Invoke-TrayDouble } })
}
function Invoke-TrayClick {
  if (((Get-Date) - $script:doubleAt) -lt $clickTimer.Interval) { return } # the tail of a double click
  $clickTimer.Stop()
  $clickTimer.Start()
}
function Invoke-TrayDouble {
  $clickTimer.Stop()
  $script:doubleAt = Get-Date
  try { if ($script:model) { Switch-Main } } catch { Write-Log $_ }
}
Connect-Tray $tray
$tray.Add_BalloonTipClicked({ Invoke-Menu 'open' })

$window.Add_MouseRightButtonUp({ param($s, $e) Show-Menu (Find-RowId $e.OriginalSource) })

# ---------- mouse ----------
function Find-RowId($node) {
  while ($node) {
    if ($node -is [System.Windows.FrameworkElement] -and $node.Tag) { return [string]$node.Tag }
    if ($node -is [System.Windows.Media.Visual]) { $node = [System.Windows.Media.VisualTreeHelper]::GetParent($node) }
    else { $node = [System.Windows.LogicalTreeHelper]::GetParent($node) }
  }
}

$magnet = [System.Windows.Interop.HwndSourceHook][Delegate]::CreateDelegate([System.Windows.Interop.HwndSourceHook], [Koukoumi.Magnet].GetMethod('Hook'))
$window.Add_SourceInitialized({
  try { [System.Windows.Interop.HwndSource]::FromHwnd((New-Object System.Windows.Interop.WindowInteropHelper($window)).Handle).AddHook($magnet) } catch { Write-Log $_ }
})

# drag anywhere to move; a click without movement opens or closes that account
$window.Add_MouseLeftButtonDown({
  param($s, $e)
  try {
    $id = Find-RowId $e.OriginalSource
    $x = $window.Left
    $y = $window.Top
    [Koukoumi.Magnet]::Grab((New-Object System.Windows.Interop.WindowInteropHelper($window)).Handle, (Get-Scale))
    $window.DragMove()
    # held by an edge it may not have moved although the mouse did: that is no click
    if (-not [Koukoumi.Magnet]::Moved -and [math]::Abs($window.Left - $x) -lt 3 -and [math]::Abs($window.Top - $y) -lt 3) {
      if ($id) {
        $prefs.expanded[$id] = -not $prefs.expanded[$id]
        Update-View $true
        Save-Prefs
      }
    } else {
      Move-IntoView $true
      Save-Place
    }
  } catch { Write-Log $_ }
})
$ui.Close.Add_MouseLeftButtonDown({ param($s, $e) $e.Handled = $true; Set-WindowShown $false })
$ui.Fold.Add_MouseLeftButtonDown({ param($s, $e) $e.Handled = $true; Set-AllExpanded (-not $script:anyOpen) })
$ui.Pin.Add_MouseLeftButtonDown({ param($s, $e) $e.Handled = $true; Set-Topmost (-not $script:model.topmost) })
$ui.Refresh.Add_MouseLeftButtonDown({ param($s, $e) $e.Handled = $true; Start-Refresh })
$ui.Around.Add_SizeChanged({ try { if ($script:pal) { Set-Cutout } } catch { Write-Log $_ } })
$window.Add_LocationChanged({ try { if ($script:veil) { Sync-Veil } } catch { Write-Log $_ } })
$window.Add_SizeChanged({ try { if ($script:veil) { Sync-Veil } } catch { Write-Log $_ } })
$window.Add_Activated({ try { if ($script:veil) { Sync-Veil } } catch { Write-Log $_ } })
$window.Add_IsVisibleChanged({ try { Sync-Veil } catch { Write-Log $_ } })
$window.Add_MouseEnter({ Set-Clarity })
$window.Add_MouseLeave({ Set-Clarity })

# grow upwards when the widget sits in the lower half, and never leave the screen
$window.Add_SizeChanged({
  param($s, $e)
  if (-not $script:shown -or $e.PreviousSize.Height -le 0) { return }
  if ($script:anchorBottom) { $window.Top -= $e.NewSize.Height - $e.PreviousSize.Height }
  $area = Get-WorkArea
  $rim = Get-Rim
  if ($window.Top + $window.ActualHeight - $rim -gt $area.bottom) { $window.Top = $area.bottom - $window.ActualHeight + $rim }
  if ($window.Top -lt $area.top - $rim) { $window.Top = $area.top - $rim }
})

# ---------- snapshot (for checking the layout without showing a window) ----------
function Save-Png($bitmap, $path) {
  $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
  $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
  $stream = [System.IO.File]::Create($path)
  $encoder.Save($stream)
  $stream.Close()
}
if ($Snapshot) {
  $script:model = (New-Client).DownloadString("$base/api/widget") | ConvertFrom-Json
  $prefs.expanded = @{}
  if ($SnapshotExpanded) { foreach ($account in @($script:model.accounts)) { $prefs.expanded[[string]$account.id] = $true } }
  Update-View $true
  $root = $window.Content
  $root.Measure((New-Object System.Windows.Size($window.Width, [double]::PositiveInfinity)))
  $height = $root.DesiredSize.Height
  $root.Arrange((New-Object System.Windows.Rect(0, 0, $window.Width, $height)))
  $root.UpdateLayout()
  $bitmap = New-Object System.Windows.Media.Imaging.RenderTargetBitmap([int]($window.Width * $SnapshotScale), [int]($height * $SnapshotScale), (96 * $SnapshotScale), (96 * $SnapshotScale), [System.Windows.Media.PixelFormats]::Pbgra32)
  $bitmap.Render($root)
  Save-Png $bitmap $Snapshot
  $tray.Icon.ToBitmap().Save("$Snapshot.tray.png")
  foreach ($size in 20, 24, 32) { (New-TrayBitmap $size).Save("$Snapshot.tray-$size.png") }
  foreach ($theme in 'dark', 'light') {
    $strip = New-StripImage $script:model.strip.items (Get-StripLook $theme) $SnapshotScale
    Save-Png $strip.bitmap "$Snapshot.strip-$theme.png"
  }
  $n = 0
  foreach ($item in @($script:model.strip.items)) {
    $box = New-StripTip $item
    $box.Measure((New-Object System.Windows.Size(400, 400)))
    $box.Arrange((New-Object System.Windows.Rect($box.DesiredSize)))
    $box.UpdateLayout()
    $picture = New-Object System.Windows.Media.Imaging.RenderTargetBitmap([int][math]::Ceiling($box.ActualWidth * $SnapshotScale), [int][math]::Ceiling($box.ActualHeight * $SnapshotScale), (96 * $SnapshotScale), (96 * $SnapshotScale), [System.Windows.Media.PixelFormats]::Pbgra32)
    $picture.Render($box)
    Save-Png $picture "$Snapshot.striptip-$n.png"
    $n++
  }
  $menuHost.Dispose()
  $tray.Dispose()
  exit 0
}

# ---------- polling ----------
$script:fails = 0
$script:rev = ''
$poller = New-Client
$poller.Add_DownloadStringCompleted({
  param($s, $e)
  try {
    if ($e.Cancelled) { $timer.Interval = [TimeSpan]::FromMilliseconds(100); return } # something was changed here: ask again, what comes back includes it
    if ($e.Error) {
      $script:fails++
      if ($script:fails -ge 6) { Stop-Widget } # the service is gone
      return
    }
    $script:fails = 0
    if (-not $s.ResponseHeaders) { return } # the next question is already out: its answer is newer
    $script:rev = [string]$s.ResponseHeaders['X-Rev']
    # ask again right away: the service holds the answer until something changes (or a few seconds pass)
    if ($script:rev) { $timer.Interval = [TimeSpan]::FromMilliseconds(30) }
    $m = $e.Result | ConvertFrom-Json
    if ($Token -and $m.token -ne $Token) { Stop-Widget; return } # a newer service is running
    $script:model = $m
    Update-View $false
    if ($script:spinning -and -not $m.busy) { # done, but a turn is finished first
      $rest = ($script:spinUntil - (Get-Date)).TotalMilliseconds
      if ($rest -gt 0) { $script:rev = ''; $timer.Interval = [TimeSpan]::FromMilliseconds($rest + 20) } else { Set-Spin $false }
    }
    Sync-Shown
    Show-Alerts $m
  } catch { Write-Log $_ }
})

$timer = New-Object System.Windows.Threading.DispatcherTimer
$timer.Interval = [TimeSpan]::FromMilliseconds(50)
$timer.Add_Tick({
  $wait = 4000
  $after = ''
  # the service answers a held question after 4 s: wait longer than that, or both happen at the same moment
  if ($script:rev) { $after = "&after=$($script:rev)"; $wait = 6000 }
  $timer.Interval = [TimeSpan]::FromMilliseconds($wait)
  if (-not $poller.IsBusy) { $poller.DownloadStringAsync((New-Object System.Uri("$base/api/widget?strip=$(Get-StripState)$after"))) }
})

[System.Windows.Threading.Dispatcher]::CurrentDispatcher.Add_UnhandledException({ param($s, $e) Write-Log $e.Exception; $e.Handled = $true })
$timer.Start()
try { [System.Windows.Threading.Dispatcher]::Run() }
catch { Write-Log $_; throw }
finally {
  $menuHost.Dispose()
  $tray.Dispose()
  if ($mutex) { try { $mutex.ReleaseMutex() } catch {} }
}
