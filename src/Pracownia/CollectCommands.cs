using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;

namespace StraznikPracowni
{
    /// <summary>
    /// „Zbierz prace” po stronie agenta. Agent otwiera u zalogowanego ucznia okienko „Oddaj pracę”, uczeń sam wybiera
    /// JEDEN plik i potwierdza wysłanie. Okienko (na koncie ucznia, więc widzi tylko to, do czego uczeń ma dostęp)
    /// kopiuje plik do folderu zbierania, a konsola nauczyciela pobiera go stamtąd zwykłym fs.read.
    /// </summary>
    internal static class CollectCommands
    {
        public const long MaxBytes = 500L * 1024 * 1024;

        private static string Root => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "StraznikPracowni", "zbieranie");

        public static Dictionary<string, object> Execute(string op, Dictionary<string, object> request, string remote)
        {
            string id = request.Str("id") ?? "";
            if (!Regex.IsMatch(id, "^[a-f0-9]{32}$")) return Fail("Nieprawidłowy identyfikator zbierania.");
            string dir = Path.Combine(Root, id);

            switch (op)
            {
                case "collect.start":
                {
                    string user = AgentCommands.LoggedOnUser();
                    if (user == null) return Fail("Nikt nie jest zalogowany.");
                    string message = (request.Str("message") ?? "").Trim();
                    if (message.Length > 300) message = message.Substring(0, 300);

                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    CreateDropFolder(dir);
                    if (!UserSession.RunPowerShellAsActiveUser(Script(dir, message), visible: true))
                        return Fail("Nikt nie jest zalogowany.");
                    AgentLog.Write($"{remote}: zbieranie pracy – okno u ucznia {user}");
                    return Ok(new Dictionary<string, object> { ["user"] = user });
                }

                case "collect.status":
                {
                    if (!Directory.Exists(dir)) return Ok(new Dictionary<string, object> { ["state"] = "gone" });
                    string result = Path.Combine(dir, "wynik.json");
                    if (!File.Exists(result)) return Ok(new Dictionary<string, object> { ["state"] = "waiting" });

                    Dictionary<string, object> r;
                    try { r = LabProtocol.FromJson(File.ReadAllText(result)); }
                    catch { return Ok(new Dictionary<string, object> { ["state"] = "waiting" }); } // plik jeszcze się zapisuje
                    if (r.Str("state") != "ready") return Ok(new Dictionary<string, object> { ["state"] = "cancelled" });

                    // Nazwa pochodzi od ucznia – pilnujemy, żeby ścieżka nie wyszła poza folder zbierania.
                    string name = Path.GetFileName(r.Str("name") ?? "");
                    string file = Path.GetFullPath(Path.Combine(dir, "praca", name));
                    if (name.Length == 0 || !file.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || !File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        return Ok(new Dictionary<string, object> { ["state"] = "cancelled" });
                    return Ok(new Dictionary<string, object>
                    {
                        ["state"] = "ready", ["name"] = name, ["path"] = file, ["size"] = new FileInfo(file).Length,
                    });
                }

                case "collect.done":
                {
                    // Znacznik zamyka okienko u ucznia (jeśli jeszcze jest), potem sprzątamy folder.
                    if (Directory.Exists(dir))
                    {
                        try { File.WriteAllText(Path.Combine(dir, "anuluj"), "1"); } catch { }
                        new Thread(() =>
                        {
                            Thread.Sleep(3000);
                            try { Directory.Delete(dir, true); } catch { }
                        }) { IsBackground = true }.Start();
                    }
                    return Ok(null);
                }

                default:
                    return Fail("Agent nie zna polecenia „" + op + "” – zaktualizuj agenta.");
            }
        }

        /// <summary>Po starcie agenta – resztki po przerwanych zbieraniach.</summary>
        public static void CleanupOld()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, true); } catch { }
        }

        /// <summary>Folder, do którego uczeń (zwykłe konto) może zapisać swój plik.</summary>
        private static void CreateDropFolder(string dir)
        {
            Directory.CreateDirectory(dir);
            var acl = Directory.GetAccessControl(dir);
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(dir, acl);
        }

        private static string Ps(string s) => "'" + (s ?? "").Replace("'", "''") + "'";

        /// <summary>Okienko „Oddaj pracę” (PowerShell + WPF, działa na koncie ucznia).</summary>
        private static string Script(string dir, string message) =>
            "$dir = " + Ps(dir) + "\n" +
            "$msg = " + Ps(message.Length > 0 ? message : "Wybierz plik ze swoją pracą i wyślij go nauczycielowi.") + "\n" +
            "$max = " + MaxBytes + "\n" +
            ScriptBody;

        private const string ScriptBody = @"
Add-Type -AssemblyName PresentationFramework
[xml]$x = @'
<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Title='Strażnik Pracowni – oddaj pracę'
 Width='540' SizeToContent='Height' WindowStartupLocation='CenterScreen' Topmost='True' ResizeMode='NoResize'
 Background='#1B1840' Foreground='White' FontFamily='Segoe UI' FontSize='14' AllowDrop='True'>
 <Window.Resources>
  <Style TargetType='Button'>
   <Setter Property='Foreground' Value='White'/><Setter Property='Background' Value='#2EFFFFFF'/>
   <Setter Property='Padding' Value='16,9'/><Setter Property='FontWeight' Value='SemiBold'/><Setter Property='Cursor' Value='Hand'/>
   <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
    <Border Name='B' Background='{TemplateBinding Background}' CornerRadius='10' Padding='{TemplateBinding Padding}'>
     <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>
    <ControlTemplate.Triggers>
     <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='B' Property='Opacity' Value='0.85'/></Trigger>
     <Trigger Property='IsEnabled' Value='False'><Setter TargetName='B' Property='Opacity' Value='0.4'/></Trigger>
    </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
  </Style>
 </Window.Resources>
 <StackPanel Margin='28,24,28,22'>
  <TextBlock Text='Nauczyciel prosi o przesłanie pracy' FontSize='21' FontWeight='SemiBold'/>
  <TextBlock Name='Msg' Margin='0,8,0,0' TextWrapping='Wrap' Foreground='#B9B5E6'/>
  <Grid Margin='0,18,0,0'>
   <Rectangle Name='Drop' RadiusX='12' RadiusY='12' Fill='#1FFFFFFF' Stroke='#7A6CFF' StrokeThickness='1.5' StrokeDashArray='5 3'/>
   <DockPanel Margin='16,16'>
    <Button Name='Pick' DockPanel.Dock='Right' Content='Wybierz plik…' VerticalAlignment='Center'/>
    <StackPanel VerticalAlignment='Center' Margin='0,0,12,0'>
     <TextBlock Name='FileText' Text='Przeciągnij tutaj plik z pracą' TextTrimming='CharacterEllipsis' Foreground='#B9B5E6'/>
     <TextBlock Name='FileHint' Text='albo kliknij przycisk obok' FontSize='12.5' Foreground='#8A86B8' Margin='0,2,0,0'/>
    </StackPanel>
   </DockPanel>
  </Grid>
  <TextBlock Name='Info' Margin='2,10,0,0' TextWrapping='Wrap' Foreground='#FF7AAE'/>
  <TextBlock Margin='2,6,0,0' TextWrapping='Wrap' Foreground='#8A86B8' FontSize='12.5'
   Text='Można wysłać jeden plik. Kilka plików spakuj do ZIP (prawy przycisk myszy → Wyślij do → Folder skompresowany) i przeciągnij plik ZIP tutaj.'/>
  <StackPanel Orientation='Horizontal' HorizontalAlignment='Right' Margin='0,20,0,0'>
   <Button Name='Cancel' Content='Nie wysyłam'/>
   <Button Name='Send' Content='Wyślij nauczycielowi' Margin='10,0,0,0' Background='#5B3CFF' IsEnabled='False'/>
  </StackPanel>
 </StackPanel>
</Window>
'@
$w = [Windows.Markup.XamlReader]::Load((New-Object System.Xml.XmlNodeReader $x))
$Pick = $w.FindName('Pick'); $Send = $w.FindName('Send'); $Cancel = $w.FindName('Cancel')
$FileText = $w.FindName('FileText'); $Info = $w.FindName('Info'); $w.FindName('Msg').Text = $msg
$s = @{ File = $null; Done = $false }
function Save-Result($o) { $o | ConvertTo-Json -Compress | Set-Content -LiteralPath (Join-Path $dir 'wynik.json') -Encoding UTF8 }
function Format-Size($b) { if ($b -lt 1MB) { '{0:N0} KB' -f [math]::Ceiling($b / 1KB) } else { '{0:N1} MB' -f ($b / 1MB) } }
$Drop = $w.FindName('Drop'); $FileHint = $w.FindName('FileHint')
function Set-File($path) {
  $f = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
  if (-not $f) { $Info.Text = 'Nie można otworzyć tego pliku.'; return }
  if ($f.PSIsContainer) { $Info.Text = 'To jest folder. Spakuj go do ZIP (prawy przycisk myszy, Wyślij do, Folder skompresowany) i przeciągnij plik ZIP.'; return }
  if ($f.Length -gt $max) { $Info.Text = 'Ten plik jest za duży (limit: ' + (Format-Size $max) + ').'; return }
  $s.File = $f; $FileText.Text = $f.Name + '   (' + (Format-Size $f.Length) + ')'; $FileText.Foreground = 'White'
  $FileHint.Text = 'Możesz przeciągnąć inny plik, aby go zamienić.'
  $Info.Text = ''; $Send.IsEnabled = $true
}
$Pick.Add_Click({
  $d = New-Object Microsoft.Win32.OpenFileDialog
  $d.Title = 'Wybierz plik z pracą'
  $d.InitialDirectory = [Environment]::GetFolderPath('Desktop')
  if ($d.ShowDialog($w)) { Set-File $d.FileName }
})
# Przeciąganie pliku z Eksploratora (albo z pulpitu) na okno.
$w.Add_DragOver({
  param($sender, $e)
  if ($e.Data.GetDataPresent([Windows.DataFormats]::FileDrop)) { $e.Effects = [Windows.DragDropEffects]::Copy; $Drop.Fill = '#405B3CFF' }
  else { $e.Effects = [Windows.DragDropEffects]::None }
  $e.Handled = $true
})
$w.Add_DragLeave({ $Drop.Fill = '#1FFFFFFF' })
$w.Add_Drop({
  param($sender, $e)
  $Drop.Fill = '#1FFFFFFF'
  $files = $e.Data.GetData([Windows.DataFormats]::FileDrop)
  if (-not $files) { return }
  if (@($files).Count -gt 1) { $Info.Text = 'Można wysłać tylko jeden plik. Kilka plików spakuj do ZIP i przeciągnij plik ZIP.'; return }
  Set-File (@($files)[0])
})
$Send.Add_Click({
  $q = [Windows.MessageBox]::Show($w, 'Wysłać plik ""' + $s.File.Name + '"" do nauczyciela?', 'Potwierdź wysłanie', 'YesNo', 'Question')
  if ($q -ne 'Yes') { return }
  try {
    $dest = Join-Path $dir 'praca'
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    Copy-Item -LiteralPath $s.File.FullName -Destination (Join-Path $dest $s.File.Name) -Force -ErrorAction Stop
    Save-Result @{ state = 'ready'; name = $s.File.Name; size = $s.File.Length }
    $s.Done = $true
    [Windows.MessageBox]::Show($w, 'Plik został wysłany do nauczyciela.', 'Gotowe', 'OK', 'Information') | Out-Null
    $w.Close()
  } catch {
    $Info.Text = 'Nie udało się wysłać pliku: ' + $_.Exception.Message + ' Jeśli plik jest otwarty w programie, zamknij go i spróbuj ponownie.'
  }
})
$Cancel.Add_Click({ $w.Close() })
$w.Add_Closing({ if (-not $s.Done) { Save-Result @{ state = 'cancelled' } } })
$start = Get-Date
$t = New-Object Windows.Threading.DispatcherTimer
$t.Interval = [TimeSpan]::FromSeconds(1)
$t.Add_Tick({
  if (Test-Path -LiteralPath (Join-Path $dir 'anuluj')) { $s.Done = $true; $w.Close() }
  elseif (((Get-Date) - $start).TotalMinutes -gt 60) { $w.Close() }
})
$t.Start()
[void]$w.ShowDialog()
";

        private static Dictionary<string, object> Ok(object data) => new Dictionary<string, object> { ["ok"] = true, ["data"] = data };
        private static Dictionary<string, object> Fail(string error) => new Dictionary<string, object> { ["ok"] = false, ["error"] = error };
    }
}
