using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("SCHATTENFELS Launcher")]
[assembly: AssemblyProduct("SCHATTENFELS")]
[assembly: AssemblyCompany("Kryvex Studios")]
[assembly: AssemblyVersion("1.0.0.0")]

/// Launcher fuer SCHATTENFELS: vergleicht das Spiel mit der Liste im Netz, laedt nur geaenderte Dateien, prueft jede und startet das Spiel.
/// Spielstaende (Spiel\Saves) und Protokolle (Spiel\Logs) fasst er nie an.
static class Launcher
{
    public const string Besitzer = "@@BESITZER@@", Lager = "@@LAGER@@", Marke = "spiel";
    public static readonly string Ort = AppDomain.CurrentDomain.BaseDirectory;

    [STAThread]
    static int Main(string[] a)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; ServicePointManager.DefaultConnectionLimit = 6;
        try { foreach (var alt in Directory.GetFiles(Ort, "*.alt")) if (Path.GetFileName(alt).StartsWith("SCHATTENFELS")) File.Delete(alt); } catch { }
        if (a.Contains("-ohnefenster"))
        {
            // Pruefbetrieb: aktualisieren ohne Fenster, Ergebnis in launcher.log
            var w = new Werk(); try { w.Pruefen(a.Contains("-gruendlich")); w.Laden(null); Werk.Log("OK Version " + w.Neu.Version + ", geladen " + w.Geladen + " Dateien / " + w.Bytes + " Bytes"); return 0; } catch (Exception e) { Werk.Log("FEHLER " + e.Message); return 1; }
        }
        bool erster; using (var sperre = new Mutex(true, "SCHATTENFELS_Launcher", out erster)) { if (!erster) { try { erster = a.Contains("-neu") && sperre.WaitOne(8000); } catch (AbandonedMutexException) { erster = true; } } if (!erster) return 0; // -neu: nach dem Selbst-Update kurz auf den alten Launcher warten
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false); Application.Run(new Fenster()); } return 0;
    }
}

sealed class Datei { public string Pfad, Sha; public long Gross, Gepackt; }

sealed class Liste
{
    public string Version = "", Datum = "", LauncherSha = ""; public readonly List<string> Neues = new List<string>(); public readonly List<Datei> Dateien = new List<Datei>();
    public static Liste Lies(string text)
    {
        var l = new Liste(); foreach (var z in text.Replace("\r", "").Split('\n'))
        {
            var t = z.Split('|'); if (t[0] == "version") { l.Version = t[1]; l.Datum = t[2]; } else if (t[0] == "neu") l.Neues.Add(t[1]); else if (t[0] == "launcher") l.LauncherSha = Sha(t[1]);
            else if (t[0] == "datei") l.Dateien.Add(new Datei { Sha = Sha(t[1]), Gross = long.Parse(t[2]), Gepackt = long.Parse(t[3]), Pfad = Pfad(t[4]) });
        }
        if (l.Version == "" || l.Dateien.Count == 0) throw new Exception("Die Liste im Netz ist unvollständig."); return l;
    }
    static string Sha(string s) { if (!Regex.IsMatch(s, "^[0-9a-f]{64}$")) throw new Exception("Ungültige Prüfsumme in der Liste."); return s; }
    /// Nur Pfade innerhalb des Spielordners, nie Spielstaende.
    static string Pfad(string p)
    {
        p = p.Replace('/', '\\'); var voll = Path.GetFullPath(Path.Combine(Werk.Spiel, p)); if (Path.IsPathRooted(p) || !voll.StartsWith(Werk.Spiel + "\\", StringComparison.OrdinalIgnoreCase)) throw new Exception("Ungültiger Pfad in der Liste."); p = voll.Substring(Werk.Spiel.Length + 1); var kopf = p.Split('\\')[0].ToLowerInvariant(); if (kopf == "saves" || kopf == "logs") throw new Exception("Die Liste enthält Spielstände."); return p;
    }
}

sealed class Werk
{
    public static readonly string Spiel = Path.Combine(Launcher.Ort, "Spiel"); static readonly string Stand = Path.Combine(Launcher.Ort, "stand.txt"), Zwischen = Path.Combine(Launcher.Ort, "Laden");
    public Liste Neu; public List<Datei> Fehlt = new List<Datei>(); public int Geladen; public long Bytes; public bool LauncherAlt; Dictionary<string, string> _anlagen; string _quelle, _zugang;

    public static void Log(string s) { try { File.AppendAllText(Path.Combine(Launcher.Ort, "launcher.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s + Environment.NewLine); } catch { } }
    public static string Exe { get { return Path.Combine(Spiel, "SCHATTENFELS.exe"); } }
    public static bool Laeuft() { foreach (var p in Process.GetProcessesByName("SCHATTENFELS")) { try { if (string.Equals(p.MainModule.FileName, Exe, StringComparison.OrdinalIgnoreCase)) return true; } catch { return true; } } return false; }
    public static string InstallierteVersion() { try { return File.ReadAllLines(Stand)[0].Split('|')[1]; } catch { return ""; } }

    static string LiesKlein(string name) { var p = Path.Combine(Launcher.Ort, name); return File.Exists(p) ? File.ReadAllText(p).Trim() : ""; }

    HttpWebRequest Frage(string url, bool roh)
    {
        var r = (HttpWebRequest)WebRequest.Create(url); r.UserAgent = "SchattenfelsLauncher"; r.Timeout = 20000; r.ReadWriteTimeout = 30000; r.AllowAutoRedirect = false; if (roh) r.Accept = "application/octet-stream";
        if (_zugang != "" && new Uri(url).Host == "api.github.com") r.Headers["Authorization"] = "Bearer " + _zugang; return r; // Schluessel geht nur an GitHub selbst, nie an die Weiterleitung
    }

    WebResponse Hole(string url, bool roh)
    {
        for (int i = 0; i < 6; i++) { var a = (HttpWebResponse)Frage(url, roh).GetResponse(); int c = (int)a.StatusCode; if (c < 300 || c >= 400) return a; string ziel = new Uri(new Uri(url), a.Headers["Location"]).AbsoluteUri; a.Close(); if (!ziel.StartsWith("https://")) throw new Exception("Unsichere Weiterleitung."); url = ziel; } throw new Exception("Zu viele Weiterleitungen.");
    }

    Stream Oeffne(string name)
    {
        if (_quelle != "") return File.OpenRead(Path.Combine(_quelle, name));
        if (_zugang == "") return Hole("https://github.com/" + Launcher.Besitzer + "/" + Launcher.Lager + "/releases/download/" + Launcher.Marke + "/" + name, true).GetResponseStream();
        if (_anlagen == null)
        {
            string api = "https://api.github.com/repos/" + Launcher.Besitzer + "/" + Launcher.Lager + "/releases/"; string id; using (var s = new StreamReader(Hole(api + "tags/" + Launcher.Marke, false).GetResponseStream())) id = Regex.Match(s.ReadToEnd(), "\"id\"\\s*:\\s*(\\d+)").Groups[1].Value; _anlagen = new Dictionary<string, string>();
            for (int seite = 1; seite < 12; seite++) { string t; using (var s = new StreamReader(Hole(api + id + "/assets?per_page=100&page=" + seite, false).GetResponseStream())) t = s.ReadToEnd(); var m = Regex.Matches(t, "\"url\"\\s*:\\s*\"(https://api\\.github\\.com/repos/[^\"]+/releases/assets/\\d+)\"[^{}]*?\"name\"\\s*:\\s*\"([^\"]+)\""); foreach (Match x in m) _anlagen[x.Groups[2].Value] = x.Groups[1].Value; if (m.Count < 100) break; }
        }
        string u; if (!_anlagen.TryGetValue(name, out u)) throw new Exception("Im Netz fehlt die Datei " + name + "."); return Hole(u, true).GetResponseStream();
    }

    public static string Summe(string p) { using (var s = File.OpenRead(p)) using (var h = SHA256.Create()) return BitConverter.ToString(h.ComputeHash(s)).Replace("-", "").ToLowerInvariant(); }

    /// Was fehlt oder ist veraltet? Schnell ueber Groesse und Aenderungszeit, gruendlich ueber die Pruefsumme jeder Datei.
    public void Pruefen(bool gruendlich)
    {
        _quelle = LiesKlein("quelle.txt"); _zugang = LiesKlein("zugang.txt"); if (_quelle != "" && !Directory.Exists(_quelle)) throw new Exception("quelle.txt zeigt auf keinen Ordner.");
        using (var s = new StreamReader(Oeffne("liste.txt"), Encoding.UTF8)) Neu = Liste.Lies(s.ReadToEnd());
        var merk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); if (File.Exists(Stand)) foreach (var z in File.ReadAllLines(Stand).Skip(1)) { var t = z.Split('|'); if (t.Length == 3) merk[t[2]] = t[0] + "|" + t[1]; }
        Fehlt.Clear(); foreach (var d in Neu.Dateien)
        {
            var f = new FileInfo(Path.Combine(Spiel, d.Pfad)); bool da = f.Exists && f.Length == d.Gross; if (da) { string m; if (gruendlich || !merk.TryGetValue(d.Pfad, out m) || m != d.Sha + "|" + f.LastWriteTimeUtc.Ticks) da = Summe(f.FullName) == d.Sha; } if (!da) Fehlt.Add(d);
        }
        LauncherAlt = Neu.LauncherSha != "" && Summe(Application.ExecutablePath) != Neu.LauncherSha; if (Fehlt.Count == 0) Merken();
    }

    public long Umfang { get { return Fehlt.GroupBy(d => d.Sha).Sum(g => g.First().Gepackt); } }

    public void Laden(Action<long, long, string> melde)
    {
        if (Fehlt.Count > 0)
        {
            if (Laeuft()) throw new Exception("Bitte erst das Spiel beenden.");
            Directory.CreateDirectory(Spiel); Directory.CreateDirectory(Zwischen); long alle = Umfang, da = 0, brauch = Fehlt.Sum(d => d.Gross) * 2 + 200000000L; try { if (new DriveInfo(Path.GetPathRoot(Launcher.Ort)).AvailableFreeSpace < brauch) throw new Exception("Zu wenig Platz: " + (brauch >> 20) + " MB werden gebraucht."); } catch (ArgumentException) { }
            foreach (var g in Fehlt.GroupBy(d => d.Sha))
            {
                var d = g.First(); string ziel = Path.Combine(Zwischen, d.Sha); if (File.Exists(ziel) && Summe(ziel) == d.Sha) { da += d.Gepackt; if (melde != null) melde(da, alle, d.Pfad); continue; } // schon beim letzten Mal geladen
                Exception fehler = null; for (int v = 0; v < 4; v++)
                {
                    long hier = 0; try { fehler = null; using (var netz = Oeffne(d.Sha + ".gz")) using (var zaehl = new Zaehler(netz, n => { hier += n; Bytes += n; if (melde != null) melde(da + hier, alle, d.Pfad); })) using (var gz = new GZipStream(zaehl, CompressionMode.Decompress)) using (var aus = File.Create(ziel + ".teil")) gz.CopyTo(aus, 1 << 17); if (Summe(ziel + ".teil") != d.Sha) throw new Exception("Prüfsumme stimmt nicht: " + d.Pfad); if (File.Exists(ziel)) File.Delete(ziel); File.Move(ziel + ".teil", ziel); break; }
                    catch (Exception e) { fehler = e; Thread.Sleep(1200 * (v + 1)); }
                }
                if (fehler != null) throw fehler; da += d.Gepackt;
            }
            // Erst wenn alles da und geprueft ist, wird das Spiel ausgetauscht: ein Abbruch beim Laden laesst die alte Version heil
            if (melde != null) melde(alle, alle, "Wird eingebaut …"); if (Laeuft()) throw new Exception("Bitte erst das Spiel beenden.");
            foreach (var d in Fehlt) { string z = Path.Combine(Spiel, d.Pfad); Directory.CreateDirectory(Path.GetDirectoryName(z)); File.Copy(Path.Combine(Zwischen, d.Sha), z, true); Geladen++; }
            // Nur Dateien wegraeumen, die der Launcher selbst eingebaut hatte
            var gilt = new HashSet<string>(Neu.Dateien.Select(d => d.Pfad), StringComparer.OrdinalIgnoreCase); if (File.Exists(Stand)) foreach (var z in File.ReadAllLines(Stand).Skip(1)) { var t = z.Split('|'); if (t.Length != 3 || gilt.Contains(t[2])) continue; var k = t[2].Split('\\')[0].ToLowerInvariant(); var voll = Path.GetFullPath(Path.Combine(Spiel, t[2])); if (k == "saves" || k == "logs" || !voll.StartsWith(Spiel + "\\", StringComparison.OrdinalIgnoreCase)) continue; try { File.Delete(voll); } catch { } }
            Merken(); try { Directory.Delete(Zwischen, true); } catch { } Log("Version " + Neu.Version + " eingebaut, " + Geladen + " Dateien"); Fehlt.Clear();
        }
        if (LauncherAlt) try { SelbstTauschen(); } catch (Exception e) { Log("Launcher-Update: " + e.Message); }
    }

    public bool Getauscht;
    void SelbstTauschen()
    {
        string ich = Application.ExecutablePath, neu = ich + ".neu"; using (var n = Oeffne(Neu.LauncherSha + ".gz")) using (var gz = new GZipStream(n, CompressionMode.Decompress)) using (var aus = File.Create(neu)) gz.CopyTo(aus); if (Summe(neu) != Neu.LauncherSha) { File.Delete(neu); throw new Exception("Prüfsumme"); }
        string alt = ich + ".alt"; if (File.Exists(alt)) File.Delete(alt); File.Move(ich, alt); try { File.Move(neu, ich); } catch { File.Move(alt, ich); throw; } LauncherAlt = false; Getauscht = true; Log("Launcher erneuert");
    }

    void Merken() { var z = new List<string> { "version|" + Neu.Version }; foreach (var d in Neu.Dateien) z.Add(d.Sha + "|" + File.GetLastWriteTimeUtc(Path.Combine(Spiel, d.Pfad)).Ticks + "|" + d.Pfad); File.WriteAllLines(Stand, z); }
}

sealed class Zaehler : Stream
{
    readonly Stream _s; readonly Action<int> _n; public Zaehler(Stream s, Action<int> n) { _s = s; _n = n; }
    public override int Read(byte[] b, int o, int c) { int r = _s.Read(b, o, c); if (r > 0) _n(r); return r; }
    public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } } public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
    public override void Flush() { } public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); } public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); } protected override void Dispose(bool d) { if (d) _s.Dispose(); base.Dispose(d); }
}

sealed class Fenster : Form
{
    [DllImport("user32.dll")] static extern bool ReleaseCapture(); [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int m, int w, int l);
    static readonly Color Papier = Color.FromArgb(226, 214, 186), Rot = Color.FromArgb(158, 32, 28), Gold = Color.FromArgb(226, 184, 98); readonly PrivateFontCollection _schriften = new PrivateFontCollection(); readonly Image _bild; readonly System.Windows.Forms.Timer _uhr = new System.Windows.Forms.Timer { Interval = 60 };
    Font _gross, _mittel, _klein; Rectangle _start = new Rectangle(48, 418, 270, 62), _pflege = new Rectangle(340, 438, 170, 26), _zu = new Rectangle(916, 12, 30, 28), _weg = new Rectangle(882, 12, 30, 28); Point _maus; volatile string _status = "Suche nach Updates …"; volatile bool _arbeit = true, _bereit; float _anteil; string _version = "", _neues = ""; Werk _w = new Werk(); IntPtr _schriftSpeicher;

    public Fenster()
    {
        Text = "SCHATTENFELS"; FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.CenterScreen; AutoScaleMode = AutoScaleMode.None; ClientSize = new Size(960, 540); DoubleBuffered = true; BackColor = Color.Black; Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); var asm = Assembly.GetExecutingAssembly();
        _bild = Image.FromStream(asm.GetManifestResourceStream("bild.jpg")); using (var s = asm.GetManifestResourceStream("schrift.ttf")) { var b = new byte[s.Length]; s.Read(b, 0, b.Length); _schriftSpeicher = Marshal.AllocCoTaskMem(b.Length); Marshal.Copy(b, 0, _schriftSpeicher, b.Length); _schriften.AddMemoryFont(_schriftSpeicher, b.Length); }
        var f = _schriften.Families[0]; _gross = new Font(f, 46f, GraphicsUnit.Pixel); _mittel = new Font(f, 25f, GraphicsUnit.Pixel); _klein = new Font(f, 15f, GraphicsUnit.Pixel); _version = Werk.InstallierteVersion(); _uhr.Tick += delegate { Invalidate(); }; _uhr.Start(); Shown += delegate { Arbeite(false); };
    }

    void Arbeite(bool gruendlich)
    {
        _arbeit = true; _bereit = false; _anteil = 0f; _status = gruendlich ? "Prüfe jede Datei …" : "Suche nach Updates …";
        var t = new Thread(delegate ()
        {
            try
            {
                _w = new Werk(); _w.Pruefen(gruendlich); _neues = string.Join("\n", _w.Neu.Neues.Take(7).Select(x => "–  " + x)); long mb = _w.Umfang >> 20; var uhr = Stopwatch.StartNew();
                _w.Laden(delegate (long da, long alle, string was) { _anteil = alle > 0 ? (float)da / alle : 1f; double s = uhr.Elapsed.TotalSeconds; string rest = s > 4 && da > 0 && da < alle ? ", noch etwa " + Dauer(s * (alle - da) / da) : ""; _status = was.StartsWith("Wird") ? was : "Lade Version " + _w.Neu.Version + ":  " + (da >> 20) + " von " + mb + " MB" + rest; });
                _version = _w.Neu.Version; _status = gruendlich ? "Alles in Ordnung." : "Das Spiel ist aktuell."; _anteil = 1f; if (_w.Getauscht) { BeginInvoke((Action)delegate { Process.Start(Application.ExecutablePath, "-neu"); Close(); }); return; }
            }
            catch (Exception e) { Werk.Log("FEHLER " + e); _anteil = 0f; bool da = File.Exists(Werk.Exe) && Werk.InstallierteVersion() != ""; _status = (e is WebException ? (((WebException)e).Response is HttpWebResponse ? "Der Update-Server lehnt ab (" + (int)((HttpWebResponse)((WebException)e).Response).StatusCode + "). Fehlt zugang.txt?" : "Keine Verbindung zum Update-Server.") : e.Message) + (da ? " Du kannst trotzdem spielen." : ""); }
            _bereit = File.Exists(Werk.Exe) && Werk.InstallierteVersion() != ""; _arbeit = false;
        }); t.IsBackground = true; t.Start();
    }

    static string Dauer(double s) { return s < 90 ? Math.Max(1, (int)s) + " Sekunden" : (int)Math.Ceiling(s / 60) + " Minuten"; }

    void Spiele()
    {
        try { if (!Werk.Laeuft()) Process.Start(new ProcessStartInfo(Werk.Exe) { WorkingDirectory = Werk.Spiel, UseShellExecute = false }); Close(); } catch (Exception e) { _status = "Start fehlgeschlagen: " + e.Message; }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit; g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.DrawImage(_bild, 0, 0, 960, 540);
        using (var b = new LinearGradientBrush(new Rectangle(0, 0, 620, 540), Color.FromArgb(225, 6, 5, 4), Color.FromArgb(0, 6, 5, 4), 0f)) g.FillRectangle(b, 0, 0, 619, 540); using (var b = new LinearGradientBrush(new Rectangle(0, 359, 960, 182), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(215, 0, 0, 0), 90f)) g.FillRectangle(b, 0, 360, 960, 180);
        T(g, "SCHATTENFELS", _gross, Papier, 46, 44); using (var p = new Pen(Rot, 2)) g.DrawLine(p, 48, 104, 430, 104); T(g, "HINTER FEINDLICHEN MAUERN", _klein, Rot, 50, 113);
        if (_neues != "") { T(g, "Neu in dieser Version", _klein, Gold, 50, 168); using (var b = new SolidBrush(Papier)) g.DrawString(_neues, _klein, b, new RectangleF(50, 194, 430, 200)); }
        bool heiss = _bereit && _start.Contains(_maus); using (var b = new SolidBrush(_bereit ? (heiss ? Color.FromArgb(196, 44, 36) : Rot) : Color.FromArgb(120, 60, 54, 48))) g.FillRectangle(b, _start); using (var p = new Pen(_bereit ? Gold : Color.FromArgb(110, 100, 90), 1.5f)) g.DrawRectangle(p, _start);
        Mitte(g, _arbeit ? "BITTE WARTEN" : _bereit ? "SPIELEN" : "NOCHMAL", _mittel, _bereit || !_arbeit ? Papier : Color.Gray, _start); if (!_arbeit) T(g, "Dateien prüfen", _klein, _pflege.Contains(_maus) ? Gold : Papier, _pflege.X, _pflege.Y + 3);
        using (var b = new SolidBrush(Color.FromArgb(150, 0, 0, 0))) g.FillRectangle(b, 48, 494, 864, 8); using (var b = new SolidBrush(Gold)) g.FillRectangle(b, 48, 494, (int)(864 * Math.Max(0f, Math.Min(1f, _anteil))), 8); T(g, _status, _klein, Papier, 47, 509);
        string v = _version == "" ? "" : "Version " + _version; var m = g.MeasureString(v, _klein); T(g, v, _klein, Color.FromArgb(170, 160, 140), 914 - m.Width, 509); Mitte(g, "×", _mittel, _zu.Contains(_maus) ? Gold : Papier, _zu); Mitte(g, "–", _mittel, _weg.Contains(_maus) ? Gold : Papier, _weg);
    }

    static void T(Graphics g, string s, Font f, Color c, float x, float y) { using (var b = new SolidBrush(Color.FromArgb(190, 0, 0, 0))) g.DrawString(s, f, b, x + 1.5f, y + 1.5f); using (var b = new SolidBrush(c)) g.DrawString(s, f, b, x, y); }
    static void Mitte(Graphics g, string s, Font f, Color c, Rectangle r) { using (var b = new SolidBrush(c)) using (var z = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }) g.DrawString(s, f, b, new RectangleF(r.X, r.Y + 3, r.Width, r.Height), z); }
    protected override void OnMouseMove(MouseEventArgs e) { _maus = e.Location; Cursor = _zu.Contains(_maus) || _weg.Contains(_maus) || !_arbeit && (_start.Contains(_maus) || _pflege.Contains(_maus)) ? Cursors.Hand : Cursors.Default; }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return; if (_zu.Contains(e.Location)) { Close(); return; } if (_weg.Contains(e.Location)) { WindowState = FormWindowState.Minimized; return; }
        if (!_arbeit && _start.Contains(e.Location)) { if (_bereit) Spiele(); else Arbeite(false); return; } if (!_arbeit && _pflege.Contains(e.Location)) { Arbeite(true); return; } ReleaseCapture(); SendMessage(Handle, 0xA1, 2, 0);
    }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); else if (e.KeyCode == Keys.Enter && !_arbeit) { if (_bereit) Spiele(); else Arbeite(false); } }
}
