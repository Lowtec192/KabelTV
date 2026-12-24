// KabelTV - einfacher TV-Viewer fuer die Live-TV-Streams einer FRITZ!Box Cable
// entwickelt von Lowtec zusammen mit Claude (Anthropic)
//
// Benoetigt: Windows 10/11 (.NET Framework 4.x ist dort eingebaut) und einen
// installierten VLC media player 3.x. Bauen: siehe build.bat

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("KabelTV")]
[assembly: AssemblyProduct("KabelTV")]
[assembly: AssemblyDescription("TV-Viewer fuer FRITZ!Box Cable")]
[assembly: AssemblyCompany("Lowtec")]
[assembly: AssemblyVersion("1.10.0.0")]
[assembly: AssemblyFileVersion("1.10.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.7.2")]

namespace KabelTV
{
    // ------------------------------------------------------------------ Daten

    class Channel
    {
        public string Name = "";
        public string Url = "";
        public bool Radio;
        public bool Favorite;
        public List<string> Options = new List<string>();
        public int Number; // Position in der Gesamtliste, wird beim Laden gesetzt
        public Channel Clone()
        {
            var c = (Channel)MemberwiseClone();
            c.Options = new List<string>(Options);
            return c;
        }
    }

    static class M3u
    {
        static readonly string[] Schemes = { "rtsp", "rtp", "udp", "http", "https", "satip" };
        // Nur harmlose VLC-Optionen aus m3u-Dateien uebernehmen
        static readonly string[] AllowedOptions = { "network-caching", "live-caching", "rtsp-tcp", "http-user-agent", "program" };

        public static bool ValidUrl(string url)
        {
            Uri u;
            return Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out u) && Schemes.Contains(u.Scheme.ToLowerInvariant());
        }

        public static string Decode(byte[] data)
        {
            try { return new UTF8Encoding(false, true).GetString(data).TrimStart('\uFEFF'); }
            catch (ArgumentException) { return Encoding.GetEncoding(1252).GetString(data); }
        }

        public static List<Channel> Parse(string text, bool radio)
        {
            var list = new List<Channel>();
            var cur = new Channel { Radio = radio };
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    // Attribute koennen Kommas in Anfuehrungszeichen enthalten
                    var m = Regex.Match(line, "^#EXTINF:(?<a>(?:\"[^\"]*\"|[^,\"])*),(?<n>.*)$", RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    cur.Name = m.Groups["n"].Value.Trim();
                    var a = m.Groups["a"].Value;
                    if (a.IndexOf("group-title=\"Radio\"", StringComparison.OrdinalIgnoreCase) >= 0) cur.Radio = true;
                    if (a.IndexOf("favorit=\"1\"", StringComparison.OrdinalIgnoreCase) >= 0) cur.Favorite = true;
                }
                else if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
                {
                    var o = line.Substring(11).Trim().TrimStart('-', ':');
                    if (AllowedOptions.Contains(o.Split('=')[0].ToLowerInvariant())) cur.Options.Add(o);
                }
                else if (!line.StartsWith("#"))
                {
                    if (ValidUrl(line))
                    {
                        cur.Url = line;
                        if (cur.Name == "") cur.Name = "Sender " + (list.Count + 1);
                        list.Add(cur);
                    }
                    cur = new Channel { Radio = radio };
                }
            }
            return list;
        }

        public static string Write(IEnumerable<Channel> channels)
        {
            var sb = new StringBuilder("#EXTM3U\r\n");
            foreach (var c in channels)
            {
                sb.Append("#EXTINF:0 group-title=\"").Append(c.Radio ? "Radio" : "TV").Append('"');
                if (c.Favorite) sb.Append(" favorit=\"1\"");
                sb.Append(',').Append(c.Name.Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
                foreach (var o in c.Options) sb.Append("#EXTVLCOPT:").Append(o).Append("\r\n");
                sb.Append(c.Url.Trim()).Append("\r\n");
            }
            return sb.ToString();
        }

        // Neue Sender einmischen: Reihenfolge, Favoriten und eigene Namen bleiben erhalten.
        // Hat sich nur der Link geaendert (z. B. neue Frequenz), wird er aktualisiert.
        public static void Merge(List<Channel> target, List<Channel> incoming, out int added, out int updated)
        {
            added = updated = 0;
            var urls = new HashSet<string>(incoming.Select(c => c.Url));
            foreach (var n in incoming)
            {
                if (target.Any(c => c.Url == n.Url)) continue;
                var old = target.FirstOrDefault(c => c.Radio == n.Radio && !urls.Contains(c.Url)
                    && string.Equals(c.Name, n.Name, StringComparison.OrdinalIgnoreCase));
                if (old != null) { old.Url = n.Url; old.Options = n.Options; updated++; }
                else { target.Add(n); added++; }
            }
        }
    }

    static class FritzBox
    {
        static readonly string[] Files = { "tvhd", "tvsd", "tv", "radio" };

        public static List<Channel> Load(string host)
        {
            host = Regex.Replace(host.Trim(), "^https?://", "", RegexOptions.IgnoreCase).TrimEnd('/');
            var hosts = new List<string> { host };
            if (host.Equals("fritz.box", StringComparison.OrdinalIgnoreCase)) hosts.Add("192.168.178.1");
            Exception last = null;
            foreach (var h in hosts)
            {
                var result = new List<Channel>();
                foreach (var f in Files)
                {
                    try
                    {
                        var text = Get("http://" + h + "/dvb/m3u/" + f + ".m3u");
                        foreach (var c in M3u.Parse(text, f == "radio"))
                            if (!result.Any(r => r.Url == c.Url)) result.Add(c);
                    }
                    catch (WebException ex)
                    {
                        last = ex;
                        if (ex.Response == null) break; // Box nicht erreichbar -> naechste Adresse
                    }
                }
                if (result.Count > 0) return result;
            }
            throw new Exception("Auf der FRITZ!Box wurde keine Senderliste gefunden."
                + (last != null ? "\n(" + last.Message + ")" : ""));
        }

        static string Get(string url)
        {
            var r = (HttpWebRequest)WebRequest.Create(url);
            r.Proxy = null;
            r.Timeout = 6000;
            r.ReadWriteTimeout = 6000;
            using (var resp = r.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                return M3u.Decode(ms.ToArray());
            }
        }
    }

    static class Store
    {
        public static string Dir;
        public static string LastUrl = "";
        public static int Volume = 80;
        public static string Host = "fritz.box";
        public static string Design = "auto"; // auto, hell, dunkel
        public static readonly string[] AppKeys = { "", "", "", "" }; // Senderlinks der App-Tasten
        public static int Buffer = 3000; // Netzwerkpuffer in ms
        static string ListFile { get { return Path.Combine(Dir, "sender.m3u"); } }
        // Zwischenspeicher fuer die Pause, Reste nach einem Absturz werden beim Start entfernt
        public static readonly string PauseDir = Path.Combine(Path.GetTempPath(), "KabelTV-Pause");
        public static void PreparePause()
        {
            try
            {
                Directory.CreateDirectory(PauseDir);
                foreach (var f in Directory.GetFiles(PauseDir, "vlc-timeshift.*")) File.Delete(f);
            }
            catch (Exception) { }
        }
        public static long FreeBytes()
        {
            try { return new DriveInfo(Path.GetPathRoot(PauseDir)).AvailableFreeSpace; }
            catch (Exception) { return long.MaxValue; }
        }
        static string IniFile { get { return Path.Combine(Dir, "einstellungen.ini"); } }

        public static void Init()
        {
            // Liegt eine sender.m3u neben der .exe, wird diese benutzt (portabel),
            // sonst der Benutzerordner.
            var exe = Path.GetDirectoryName(Application.ExecutablePath);
            Dir = File.Exists(Path.Combine(exe, "sender.m3u")) && Writable(exe) ? exe
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KabelTV");
            Directory.CreateDirectory(Dir);
            PreparePause();
            var bundled = Path.Combine(exe, "sender.m3u");
            if (Dir != exe && File.Exists(bundled) && !File.Exists(ListFile)) File.Copy(bundled, ListFile);
            if (!File.Exists(IniFile)) return;
            foreach (var l in File.ReadAllLines(IniFile, Encoding.UTF8))
            {
                var i = l.IndexOf('=');
                if (i < 0) continue;
                var v = l.Substring(i + 1);
                switch (l.Substring(0, i))
                {
                    case "letzter": LastUrl = v; break;
                    case "box": if (v != "") Host = v; break;
                    default: if (l.StartsWith("fb ", StringComparison.Ordinal)) RemoteKeys.Read(l.Substring(3, i - 3), v); break;
                    case "taste1": case "taste2": case "taste3": case "taste4": AppKeys[l[5] - '1'] = v; break;
                    case "design": if (v == "hell" || v == "dunkel") Design = v; break;
                    case "puffer": int p; if (int.TryParse(v, out p)) Buffer = Math.Max(300, Math.Min(20000, p)); break;
                    case "lautstaerke": int n; if (int.TryParse(v, out n)) Volume = Math.Max(0, Math.Min(100, n)); break;
                }
            }
        }

        static bool Writable(string dir)
        {
            try
            {
                var t = Path.Combine(dir, "~kabeltv.tmp");
                File.WriteAllText(t, "");
                File.Delete(t);
                return true;
            }
            catch { return false; }
        }

        public static List<Channel> LoadList()
        {
            return File.Exists(ListFile) ? M3u.Parse(M3u.Decode(File.ReadAllBytes(ListFile)), false) : new List<Channel>();
        }

        // Erst in eine Nebendatei schreiben, damit bei Stromausfall nichts verloren geht
        public static void SaveList(List<Channel> l) { Safe(ListFile, M3u.Write(l)); }

        public static void SaveSettings()
        {
            try { Safe(IniFile, "letzter=" + LastUrl + "\r\nbox=" + Host + "\r\ndesign=" + Design + "\r\npuffer=" + Buffer + "\r\nlautstaerke=" + Volume + "\r\n"
                + string.Concat(AppKeys.Select((u, i) => "taste" + (i + 1) + "=" + u + "\r\n")) + RemoteKeys.Write()); }
            catch (Exception) { /* Einstellungen sind nicht kritisch */ }
        }

        static void Safe(string file, string text)
        {
            var tmp = file + ".neu";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(file)) File.Delete(file);
            File.Move(tmp, file);
        }
    }

    // ------------------------------------------------------------ Senderlogos

    // Logos kommen nur aus dem Ordner "logos" neben der Senderliste, es wird nichts aus dem
    // Internet geladen. Der Dateiname entspricht dem Sendernamen, Schreibweise egal:
    // "NDR 90,3.png", "ndr_903.png" und "ndr903.jpg" passen alle zu "NDR 90,3".
    static class Logos
    {
        static readonly string[] Types = { ".png", ".jpg", ".jpeg", ".gif", ".bmp" };
        static string Folder { get { return Path.Combine(Store.Dir, "logos"); } }

        // "MDR THÜR Mitte-W" -> "mdr_thuer_mittew"
        public static string FileName(string name)
        {
            var n = name.ToLowerInvariant().Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss");
            n = Regex.Replace(n, @"[\s_/+]+", "_");
            return Regex.Replace(n, "[^a-z0-9_*()]", "").Trim('_');
        }

        static string LocalFile(string file) { return Path.Combine(Folder, file.Replace('*', '_') + ".png"); }

        static string Key(string name) { return Regex.Replace(FileName(name), "[^a-z0-9]", ""); }

        // Laeuft im Hintergrund, liefert null wenn es kein Logo gibt
        public static Bitmap Load(string channel)
        {
            var file = FileName(channel);
            if (file == "") return null;
            try
            {
                var own = LocalFile(file); // per Rechtsklick gewaehltes Bild geht vor
                if (File.Exists(own)) return Read(File.ReadAllBytes(own));
            }
            catch (Exception) { /* beschaedigte Datei: weiter suchen */ }
            try
            {
                var key = Key(channel);
                if (key == "" || !Directory.Exists(Folder)) return null;
                var hit = Directory.GetFiles(Folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault(f =>
                    Types.Contains(Path.GetExtension(f).ToLowerInvariant()) && Key(Path.GetFileNameWithoutExtension(f)) == key
                    && !string.Equals(f, LocalFile(file), StringComparison.OrdinalIgnoreCase));
                return hit == null ? null : Read(File.ReadAllBytes(hit));
            }
            catch (Exception) { return null; }
        }

        // Eigenes Bild fuer einen Sender uebernehmen
        public static void Assign(string channel, string source)
        {
            using (var b = Read(File.ReadAllBytes(source)))
            {
                Directory.CreateDirectory(Folder);
                b.Save(LocalFile(FileName(channel)), System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        static Bitmap Read(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var i = Image.FromStream(ms)) return new Bitmap(i);
        }
    }

    // ---------------------------------------------------------------- libVLC

    static class Vlc
    {
        const string L = "libvlc";
        const CallingConvention C = CallingConvention.Cdecl;
        [DllImport(L, CallingConvention = C)] public static extern IntPtr libvlc_new(int argc, IntPtr[] argv);
        [DllImport(L, CallingConvention = C)] public static extern IntPtr libvlc_media_new_location(IntPtr i, byte[] mrl);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_media_add_option(IntPtr m, byte[] o);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_media_release(IntPtr m);
        [DllImport(L, CallingConvention = C)] public static extern IntPtr libvlc_media_player_new(IntPtr i);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_media_player_set_media(IntPtr p, IntPtr m);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_media_player_play(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_media_player_stop(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_media_player_set_hwnd(IntPtr p, IntPtr h);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_media_player_set_xwindow(IntPtr p, uint h);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_media_player_set_pause(IntPtr p, int on);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_media_player_can_pause(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_media_player_get_state(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern uint libvlc_media_player_has_vout(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_audio_set_volume(IntPtr p, int v);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_audio_set_mute(IntPtr p, int v);
        [DllImport(L, CallingConvention = C)] public static extern IntPtr libvlc_audio_get_track_description(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_audio_get_track(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_audio_set_track(IntPtr p, int t);
        [DllImport(L, CallingConvention = C)] public static extern IntPtr libvlc_video_get_spu_description(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_video_get_spu(IntPtr p);
        [DllImport(L, CallingConvention = C)] public static extern int libvlc_video_set_spu(IntPtr p, int t);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_video_set_teletext(IntPtr p, int page);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_track_description_list_release(IntPtr t);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_video_set_mouse_input(IntPtr p, uint on);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_video_set_key_input(IntPtr p, uint on);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_video_set_marquee_int(IntPtr p, uint o, int v);
        [DllImport(L, CallingConvention = C)] public static extern void libvlc_video_set_marquee_string(IntPtr p, uint o, byte[] s);

        public static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }

        public static string FromUtf8(IntPtr p)
        {
            if (p == IntPtr.Zero) return "";
            int n = 0;
            while (Marshal.ReadByte(p, n) != 0) n++;
            var b = new byte[n];
            Marshal.Copy(p, b, 0, n);
            return Encoding.UTF8.GetString(b);
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TrackDesc { public int Id; public IntPtr Name; public IntPtr Next; }
    }

    static class Win
    {
        public static readonly bool IsWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetDllDirectory(string d);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibrary(string f);
        [DllImport("kernel32")] public static extern uint SetThreadExecutionState(uint f);
        [DllImport("user32")] public static extern bool SetProcessDPIAware();
        [DllImport("user32", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, string l);
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLEND { public byte Op, Flags, Alpha, Format; }
        [DllImport("user32")] public static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
        [DllImport("user32")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pos, ref POINT size, IntPtr src, ref POINT srcPos, int key, ref BLEND f, int flags);
        [DllImport("user32")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32")] public static extern bool DeleteObject(IntPtr o);
        [DllImport("user32")] public static extern void mouse_event(uint f, int x, int y, uint d, IntPtr i);
        [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int s);

        public static string FindVlc()
        {
            var dirs = new List<string> { Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "vlc") };
            foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
                try
                {
                    using (var b = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view))
                    using (var k = b.OpenSubKey(@"SOFTWARE\VideoLAN\VLC"))
                        if (k != null) dirs.Add(k.GetValue("InstallDir") as string);
                }
                catch (Exception) { }
            dirs.Add(@"C:\Program Files\VideoLAN\VLC");
            dirs.Add(@"C:\Program Files (x86)\VideoLAN\VLC");
            return dirs.FirstOrDefault(d => !string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "libvlc.dll")));
        }

        // Maschinentyp aus dem PE-Header: 0x8664 = 64 Bit, 0x14c = 32 Bit
        public static int Machine(string file)
        {
            using (var r = new BinaryReader(File.OpenRead(file)))
            {
                r.BaseStream.Position = 0x3c;
                r.BaseStream.Position = r.ReadInt32() + 4;
                return r.ReadUInt16();
            }
        }
    }

    class Track { public int Id; public string Name; public bool Active; }

    // Alle libVLC-Aufrufe laufen in einem eigenen Thread, damit das Fenster beim
    // Senderwechsel nie einfriert. Der alte Stream wird immer erst beendet, damit
    // die FRITZ!Box den Tuner freigibt.
    class Player
    {
        readonly BlockingCollection<Action> jobs = new BlockingCollection<Action>();
        readonly Thread thread;
        readonly IntPtr handle;
        IntPtr vlc, mp;
        volatile Channel wanted;
        volatile bool stopping;
        int volume = 80;
        bool muted;
        int lastState = -1;

        public volatile int State;       // 1 oeffnet, 3 spielt, 5 gestoppt, 6 Ende, 7 Fehler
        public volatile bool HasVideo;
        public volatile string Error;
        public DateTime Started = DateTime.MinValue;

        // Teletext: VLC sammelt Seiten nur, solange die Textspur aktiv ist. Darum laeuft sie
        // im Hintergrund auf einer Seite mit, die es nicht gibt (unsichtbar) -> Seiten sind sofort da.
        const int HiddenPage = 1;
        public volatile int TextState;   // 0 unbekannt, 1 vorhanden, 2 kein Teletext
        int textPage, parkTries, userSpu = -1;
        bool parked;
        DateTime parkAt = DateTime.MaxValue, resendAt = DateTime.MaxValue;

        public Player(IntPtr window)
        {
            handle = window;
            thread = new Thread(Run) { IsBackground = true, Name = "libvlc" };
            thread.Start();
        }

        void Run()
        {
            try
            {
                var args = new[] { "--no-video-title-show", "--no-stats", "--quiet" };
                var ptr = args.Select(a => { var b = Vlc.Utf8(a); var p = Marshal.AllocHGlobal(b.Length); Marshal.Copy(b, 0, p, b.Length); return p; }).ToArray();
                vlc = Vlc.libvlc_new(ptr.Length, ptr);
                if (vlc == IntPtr.Zero) { Error = "VLC konnte nicht gestartet werden."; return; }
                mp = Vlc.libvlc_media_player_new(vlc);
                if (Win.IsWindows) Vlc.libvlc_media_player_set_hwnd(mp, handle);
                else Vlc.libvlc_media_player_set_xwindow(mp, (uint)handle.ToInt64());
                Vlc.libvlc_video_set_mouse_input(mp, 0);
                Vlc.libvlc_video_set_key_input(mp, 0);
            }
            catch (Exception ex) { Error = "VLC konnte nicht geladen werden: " + ex.Message; return; }

            while (!stopping)
            {
                Action a;
                if (jobs.TryTake(out a, 200))
                    try { a(); } catch (Exception ex) { Error = ex.Message; }
                State = Vlc.libvlc_media_player_get_state(mp);
                HasVideo = Vlc.libvlc_media_player_has_vout(mp) > 0;
                if (State == 3 && lastState != 3) ApplyAudio();
                lastState = State;
                if (State == 3 && HasVideo) TextLoop();
            }
            Vlc.libvlc_media_player_stop(mp);
        }

        void TextLoop()
        {
            var now = DateTime.UtcNow;
            if (textPage > 0)
            {
                if (now < resendAt) return;
                resendAt = DateTime.MaxValue;
                if (Vlc.libvlc_video_get_spu(mp) < 0) { textPage = 0; TextState = 2; Park(1000); return; }
                // Beim Oeffnen springt VLC evtl. auf die Untertitelseite -> Wunschseite nochmals setzen
                Vlc.libvlc_video_set_teletext(mp, textPage);
                TextState = 1;
            }
            else if (!parked && userSpu < 0 && now >= parkAt)
            {
                if (Vlc.libvlc_video_get_spu(mp) >= 0) { parked = true; return; }
                if (++parkTries > 15) { parkAt = DateTime.MaxValue; return; }
                Vlc.libvlc_video_set_teletext(mp, HiddenPage);
                parkAt = now.AddSeconds(1);
            }
        }

        void Park(int ms) { parked = false; parkTries = 0; parkAt = DateTime.UtcNow.AddMilliseconds(ms); }

        public void ShowText(int page)
        {
            TextState = 0;
            jobs.Add(() =>
            {
                textPage = page;
                Vlc.libvlc_video_set_teletext(mp, page);
                resendAt = DateTime.UtcNow.AddMilliseconds(500);
            });
        }

        public void HideText() { jobs.Add(() => Subtitle(userSpu)); }

        void Subtitle(int id)
        {
            textPage = 0;
            userSpu = id;
            Vlc.libvlc_video_set_teletext(mp, 100); // Startwert, damit Teletext-Untertitel ihre eigene Seite waehlen
            Vlc.libvlc_video_set_spu(mp, -1);
            if (id >= 0) Vlc.libvlc_video_set_spu(mp, id); else Park(500);
        }

        void ApplyAudio()
        {
            Vlc.libvlc_audio_set_volume(mp, volume);
            Vlc.libvlc_audio_set_mute(mp, muted ? 1 : 0);
        }

        public void Play(Channel c)
        {
            wanted = c;
            Started = DateTime.UtcNow;
            jobs.Add(() =>
            {
                if (wanted != c) return; // inzwischen weitergeschaltet
                Vlc.libvlc_media_player_stop(mp);
                lastState = -1;
                Vlc.libvlc_video_set_teletext(mp, 100); // ohne laufenden Stream nur der Startwert
                textPage = 0; userSpu = -1; TextState = 0; resendAt = DateTime.MaxValue;
                Park(1500);
                if (wanted != c) return;
                var m = Vlc.libvlc_media_new_location(vlc, Vlc.Utf8(c.Url));
                if (m == IntPtr.Zero) { Error = "Der Link ist ungültig."; return; }
                // Der eigene Puffer ersetzt den Wert aus der m3u (FRITZ!Box: 1000 ms)
                Vlc.libvlc_media_add_option(m, Vlc.Utf8(":network-caching=" + Store.Buffer));
                Vlc.libvlc_media_add_option(m, Vlc.Utf8(":vbi-opaque"));
                Vlc.libvlc_media_add_option(m, Vlc.Utf8(":input-timeshift-path=" + Store.PauseDir)); 
                foreach (var o in c.Options.Where(o => !o.StartsWith("network-caching", StringComparison.OrdinalIgnoreCase))) Vlc.libvlc_media_add_option(m, Vlc.Utf8(":" + o));
                Vlc.libvlc_media_player_set_media(mp, m);
                Vlc.libvlc_media_release(m);
                Vlc.libvlc_media_player_play(mp);
                Started = DateTime.UtcNow;
            });
        }

        // VLC speichert den Livestream waehrend der Pause selbst zwischen (Timeshift) und
        // spielt danach zeitversetzt weiter
        public volatile bool PauseFailed;
        public void Pause(bool on)
        {
            PauseFailed = false;
            jobs.Add(() =>
            {
                if (on && Vlc.libvlc_media_player_can_pause(mp) == 0) { PauseFailed = true; return; }
                Vlc.libvlc_media_player_set_pause(mp, on ? 1 : 0);
            });
        }

        public void Stop() { wanted = null; jobs.Add(() => { if (wanted == null) Vlc.libvlc_media_player_stop(mp); }); }

        public void SetAudio(int v, bool mute) { jobs.Add(() => { volume = v; muted = mute; ApplyAudio(); }); }

        public void Osd(string text, int size)
        {
            // VLC schickt den Text durch strftime. Ein einzelnes "%" ist dort ungueltig und
            // laesst den Bild-Thread von VLC unter Windows endlos haengen -> verdoppeln.
            text = text.Replace("%", "%%");
            jobs.Add(() =>
            {
                Vlc.libvlc_video_set_marquee_int(mp, 0, 1);        // an
                Vlc.libvlc_video_set_marquee_int(mp, 4, textPage > 0 ? 10 : 5); // oben links, im Teletext unten rechts
                Vlc.libvlc_video_set_marquee_int(mp, 2, 0xFFFFFF); // Farbe
                Vlc.libvlc_video_set_marquee_int(mp, 3, 255);
                Vlc.libvlc_video_set_marquee_int(mp, 6, size);
                Vlc.libvlc_video_set_marquee_int(mp, 7, 2500);     // Anzeigedauer ms
                Vlc.libvlc_video_set_marquee_int(mp, 8, 30);
                Vlc.libvlc_video_set_marquee_int(mp, 9, 30);
                Vlc.libvlc_video_set_marquee_string(mp, 1, Vlc.Utf8(text));
            });
        }

        public void Tracks(Action<List<Track>, List<Track>> done)
        {
            jobs.Add(() => done(
                Read(Vlc.libvlc_audio_get_track_description(mp), Vlc.libvlc_audio_get_track(mp)),
                Read(Vlc.libvlc_video_get_spu_description(mp), parked && userSpu < 0 && textPage == 0 ? -1 : Vlc.libvlc_video_get_spu(mp))));
        }

        static List<Track> Read(IntPtr head, int active)
        {
            var l = new List<Track>();
            for (var p = head; p != IntPtr.Zero;)
            {
                var t = (Vlc.TrackDesc)Marshal.PtrToStructure(p, typeof(Vlc.TrackDesc));
                l.Add(new Track { Id = t.Id, Name = t.Id < 0 ? "Aus" : Vlc.FromUtf8(t.Name), Active = t.Id == active });
                p = t.Next;
            }
            if (head != IntPtr.Zero) Vlc.libvlc_track_description_list_release(head);
            return l;
        }

        public void SetAudioTrack(int id) { jobs.Add(() => Vlc.libvlc_audio_set_track(mp, id)); }
        public void SetSubtitle(int id) { jobs.Add(() => Subtitle(id)); }
        public void Shutdown() { stopping = true; jobs.Add(() => { }); }
        public bool Finished { get { return !thread.IsAlive; } }
    }

    // Tasten der Fernbedienung und ihre Funktionen. Gespeichert wird nur, was vom Standard
    // abweicht, z. B. "fb 2:223=vollbildwechsel" (Report-ID:Code in Hex).
    static class RemoteKeys
    {
        public const int Up = 0x10052, Down = 0x10051, Left = 0x10050, Right = 0x1004F, Ok = 0x10028, Back = 0x100F1, Power = 0x10066;

        public class Key { public int Code; public string Name, Default; }
        static Key K(int code, string name, string def) { return new Key { Code = code, Name = name, Default = def }; }
        public static readonly Key[] All =
        {
            K(Power, "Ein/Aus", "standby"), K(0x20221, "Mikrofon", "info"),
            K(Up, "Hoch", "hoch"), K(Down, "Runter", "runter"), K(Left, "Links", "liste"), K(Right, "Rechts", "info"), K(Ok, "OK", "ok"),
            K(Back, "Zurück", "letzter"), K(0x20223, "Home (Haus)", "vollbild"), K(0x20040, "Menü", "liste"),
            K(0x200B4, "Zurückspulen", ""), K(0x200CD, "Play/Pause", "pause"), K(0x200B3, "Vorspulen", "live"),
            K(0x200E9, "Lauter", "lauter"), K(0x200EA, "Leiser", "leiser"), K(0x200E2, "Stumm", "stumm"), K(0x2008D, "TV-Taste", "text"),
            K(0xEF00A1, "App-Taste 1", "fav1"), K(0xEF00A2, "App-Taste 2", "fav2"), K(0xEF00A3, "App-Taste 3", "fav3"), K(0xEF00A4, "App-Taste 4", "fav4")
        };

        // Kennung in der ini-Datei, Text im Menue; null = Trennlinie
        public static readonly string[][] Actions =
        {
            new[] { "", "Keine Funktion" }, null,
            new[] { "hoch", "Vorheriger Sender in der Liste" }, new[] { "runter", "Nächster Sender in der Liste" }, new[] { "letzter", "Zuletzt gesehener Sender" },
            new[] { "ok", "Senderliste öffnen / Sender auswählen" }, new[] { "liste", "Senderliste öffnen / schließen" }, null,
            new[] { "fav1", "Lieblingssender 1" }, new[] { "fav2", "Lieblingssender 2" }, new[] { "fav3", "Lieblingssender 3" }, new[] { "fav4", "Lieblingssender 4" }, null,
            new[] { "lauter", "Lauter" }, new[] { "leiser", "Leiser" }, new[] { "stumm", "Ton aus / an" }, null,
            new[] { "pause", "Pause / weiter" }, new[] { "live", "Zurück zum Livebild" }, new[] { "text", "Teletext ein / aus" }, new[] { "info", "Sendername und Uhrzeit" }, null,
            new[] { "vollbild", "Fernsehbild im Vollbild" }, new[] { "vollbildwechsel", "Vollbild ein / aus" }, new[] { "standby", "Fernsehen aus / ein" }
        };

        public static Dictionary<int, string> Map = Defaults();
        public static Dictionary<int, string> Defaults() { return All.ToDictionary(k => k.Code, k => k.Default); }

        // Die OK-Taste meldet sich je nach Modell verschieden
        public static int Normal(int code) { return code == 0x10058 || code == 0x20041 ? Ok : code; }
        public static string Action(int code) { string a; return Map.TryGetValue(code, out a) ? a : ""; }
        public static string Id(int code) { return (code >> 16) + ":" + (code & 0xFFFF).ToString("X"); }
        public static string Name(int code) { var k = All.FirstOrDefault(x => x.Code == code); return k != null ? k.Name : "Weitere Taste (" + Id(code) + ")"; }
        public static string Label(string action) { return Actions.First(a => a != null && a[0] == action)[1]; }

        public static void Read(string id, string action)
        {
            var w = id.Split(':');
            int rep, code;
            if (w.Length != 2 || !int.TryParse(w[0], out rep) || !int.TryParse(w[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code)) return;
            if (Actions.Any(a => a != null && a[0] == action)) Map[rep << 16 | code] = action;
        }

        public static string Write()
        {
            var def = Defaults();
            return string.Concat(Map.Where(m => (def.ContainsKey(m.Key) ? def[m.Key] : "") != m.Value).OrderBy(m => m.Key).Select(m => "fb " + Id(m.Key) + "=" + m.Value + "\r\n"));
        }
    }

    // Fernbedienung ueber den FireRemote-Empfaenger (XIAO ESP32-C6 am USB-Anschluss).
    // Sucht selbst nach dem Anschluss, vertraegt Ein- und Ausstecken im laufenden Betrieb.
    class Remote
    {
        public event Action<int, bool> Key;   // Report-ID << 16 | Code, gedrueckt
        public event Action Status;
        public volatile bool Plugged, Connected;
        public volatile int Battery = -1;
        volatile bool stop;
        readonly HashSet<string> foreign = new HashSet<string>(); // andere ESP32-Boards in Ruhe lassen

        public void Start() { new Thread(Run) { IsBackground = true, Name = "Fernbedienung" }.Start(); }
        public void Stop() { stop = true; }

        // Der USB-Anschluss des ESP32 meldet sich immer mit dieser Kennung
        static List<string> Ports()
        {
            var l = new List<string>();
            var fix = Environment.GetEnvironmentVariable("KABELTV_PORT");
            if (!string.IsNullOrEmpty(fix)) { l.Add(fix); return l; }
            if (!Win.IsWindows) return l;
            try
            {
                var present = new HashSet<string>(System.IO.Ports.SerialPort.GetPortNames(), StringComparer.OrdinalIgnoreCase);
                using (var usb = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB"))
                    foreach (var id in usb.GetSubKeyNames().Where(n => n.StartsWith("VID_303A&PID_1001", StringComparison.OrdinalIgnoreCase)))
                        using (var k = usb.OpenSubKey(id))
                            foreach (var inst in k.GetSubKeyNames())
                                using (var p = k.OpenSubKey(inst + @"\Device Parameters"))
                                {
                                    var name = p == null ? null : p.GetValue("PortName") as string;
                                    if (name != null && present.Contains(name) && !l.Contains(name)) l.Add(name);
                                }
            }
            catch (Exception) { }
            return l;
        }

        void Run()
        {
            while (!stop)
            {
                var ports = Ports();
                foreign.IntersectWith(ports);
                foreach (var p in ports)
                    if (!stop && !foreign.Contains(p)) Listen(p);
                for (int i = 0; i < 20 && !stop; i++) Thread.Sleep(100);
            }
        }

        void Listen(string name)
        {
            var port = new System.IO.Ports.SerialPort(name, 115200) { NewLine = "\n", ReadTimeout = 500, WriteTimeout = 500, DtrEnable = false, RtsEnable = false };
            try
            {
                port.Open();
                port.DiscardInBuffer();
                port.Write("?");
                var since = DateTime.UtcNow;
                var known = false;
                while (!stop)
                {
                    string line;
                    try { line = port.ReadLine().Trim(); }
                    catch (TimeoutException)
                    {
                        if (!known && (DateTime.UtcNow - since).TotalSeconds > 4) { foreign.Add(name); return; }
                        if (!known) port.Write("?");
                        if (known && !Ports().Contains(name)) return; // abgezogen
                        continue;
                    }
                    var w = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (w.Length < 2 || w[0] != "FR") continue;
                    if (w[1] == "HELLO") { known = true; Plugged = true; Tell(); }
                    if (!known) continue;
                    int id, code, n;
                    if (w[1] == "STATE" && w.Length > 2) { Connected = w[2] == "verbunden"; Tell(); }
                    else if (w[1] == "BAT" && w.Length > 2 && int.TryParse(w[2], out n)) { Battery = n; Tell(); }
                    else if (w[1] == "KEY" && w.Length > 4 && int.TryParse(w[2], out id) && int.TryParse(w[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                        if (Key != null) Key(id << 16 | code, w[4] == "1");
                }
            }
            catch (Exception) { /* belegt oder abgezogen: spaeter erneut */ }
            finally
            {
                try { port.Close(); } catch (Exception) { }
                var was = Plugged;
                Plugged = Connected = false; Battery = -1;
                if (was) Tell();
            }
        }

        void Tell() { if (Status != null) Status(); }
    }

    // ------------------------------------------------------------ Oberflaeche

    static class Ui
    {
        // Farben des aktuellen Designs, siehe Apply()
        public static bool Dark;
        public static Color Back, Side, Head, Card, Border, Hover, Text, Dim, Line, Track, AccentA, AccentB, OnAccent;
        public static readonly Color Star = Color.FromArgb(0xf9, 0xb4, 0x16);
        public static readonly Color[] Coral = { C(0xe8604f), C(0xd64a3a) }, Blue = { C(0x2f8fd3), C(0x2079bb) };
        static Color C(int rgb) { return Color.FromArgb(255, Color.FromArgb(rgb)); }

        public static void Apply(bool dark)
        {
            Dark = dark;
            Back = C(dark ? 0x171a21 : 0xf1f4f9); Side = C(dark ? 0x1c2028 : 0xeceff8); Head = C(dark ? 0x1b1f27 : 0xfbfcfe);
            Card = C(dark ? 0x262b35 : 0xffffff); Border = C(dark ? 0x383f4c : 0xd3d9e8); Hover = C(dark ? 0x333a47 : 0xe6eefb);
            Text = C(dark ? 0xf1f3f6 : 0x1b2236); Dim = C(dark ? 0x9ba4b2 : 0x5a647a); Line = C(dark ? 0x2c323d : 0xdfe4ef);
            Track = C(dark ? 0x262b35 : 0xdde2f0);
            AccentA = C(dark ? 0x3fdc8b : 0x1c86b8); AccentB = C(dark ? 0x3fdc8b : 0x17936e); OnAccent = C(dark ? 0x0d1c14 : 0xffffff);
        }

        // "auto" folgt der Windows-Einstellung fuer Apps
        public static bool WantDark(string design)
        {
            if (design == "hell") return false;
            if (design == "dunkel" || !Win.IsWindows) return true;
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return k == null || !Equals(k.GetValue("AppsUseLightTheme"), 1);
            }
            catch (Exception) { return true; }
        }

        // Titelleiste passend einfaerben (Farbe ab Windows 11, sonst nur hell/dunkel)
        public static void Caption(Form f)
        {
            if (!Win.IsWindows || !f.IsHandleCreated) return;
            try
            {
                int on = Dark ? 1 : 0, bg = ColorTranslator.ToWin32(Head), fg = ColorTranslator.ToWin32(Text);
                Win.DwmSetWindowAttribute(f.Handle, 20, ref on, 4);
                Win.DwmSetWindowAttribute(f.Handle, 35, ref bg, 4);
                Win.DwmSetWindowAttribute(f.Handle, 36, ref fg, 4);
            }
            catch (Exception) { }
        }

        public static float Scale = 1f;
        public static int S(int v) { return (int)Math.Round(v * Scale); }
        public static Font F(float px, FontStyle st = FontStyle.Regular) { return new Font("Segoe UI", px * Scale, st, GraphicsUnit.Pixel); }

        public static PillButton Btn(string text, int width, EventHandler click, Glyph icon = Glyph.None, Look look = Look.Normal)
        {
            var b = new PillButton { Text = text, Width = S(width), Height = S(40), Margin = new Padding(S(4), S(6), S(4), S(4)), Icon = icon, Look = look, Font = F(15, look == Look.Normal ? FontStyle.Regular : FontStyle.Bold) };
            if (click != null) b.Click += click;
            return b;
        }

        // Ohne EndEllipsis und mit unbegrenzter Flaeche messen: Windows liefert sonst nur
        // die Breite des bereits gekuerzten Textes (fast 0)
        public static int TextWidth(Graphics g, string text, Font f)
        {
            return TextRenderer.MeasureText(g, text, f, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding).Width;
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            var d = Math.Max(1f, Math.Min(2 * rad, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Abgerundete Flaeche mit Verlauf und Rand
        public static void Box(Graphics g, RectangleF r, float rad, Color a, Color b, Color border)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            r = new RectangleF(r.X + .5f, r.Y + .5f, r.Width - 1, r.Height - 1);
            if (r.Width < 2 || r.Height < 2) return;
            using (var p = Round(r, rad))
            using (var f = new LinearGradientBrush(new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), a, b, 0f))
            using (var pen = new Pen(border)) { g.FillPath(f, p); g.DrawPath(pen, p); }
        }

        public static void DrawStar(Graphics g, float cx, float cy, float rad, bool fill, Color col)
        {
            var pts = Enumerable.Range(0, 10).Select(i =>
            {
                var a = -Math.PI / 2 + i * Math.PI / 5; var q = i % 2 == 0 ? rad : rad * 0.48;
                return new PointF((float)(cx + q * Math.Cos(a)), (float)(cy + q * Math.Sin(a)));
            }).ToArray();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var p = new Pen(col, 1.5f * Scale) { LineJoin = LineJoin.Round })
            {
                if (fill) using (var b = new SolidBrush(col)) g.FillPolygon(b, pts);
                g.DrawPolygon(p, pts);
            }
        }

        // Symbole auf einem 16er-Raster, damit keine Symbolschrift noetig ist
        public static void Draw(Graphics g, Glyph i, float x, float y, float size, Color col)
        {
            if (i == Glyph.None) return;
            var st = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(x, y);
            g.ScaleTransform(size / 16f, size / 16f);
            using (var b = new SolidBrush(col))
            using (var p = new Pen(col, 1.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                switch (i)
                {
                    case Glyph.Up: g.FillPolygon(b, new[] { new PointF(8, 3), new PointF(14, 13), new PointF(2, 13) }); break;
                    case Glyph.Down: g.FillPolygon(b, new[] { new PointF(8, 13), new PointF(14, 3), new PointF(2, 3) }); break;
                    case Glyph.Pause:
                        using (var q = Round(new RectangleF(3, 2.5f, 3.6f, 11), 1)) g.FillPath(b, q);
                        using (var q = Round(new RectangleF(9.4f, 2.5f, 3.6f, 11), 1)) g.FillPath(b, q);
                        break;
                    case Glyph.Play: g.FillPolygon(b, new[] { new PointF(4, 2), new PointF(4, 14), new PointF(14, 8) }); break;
                    case Glyph.Minus: g.DrawLine(p, 3, 8, 13, 8); break;
                    case Glyph.Plus: g.DrawLine(p, 3, 8, 13, 8); g.DrawLine(p, 8, 3, 8, 13); break;
                    case Glyph.Sound:
                    case Glyph.Muted:
                        g.DrawPolygon(p, new[] { new PointF(1, 6), new PointF(4, 6), new PointF(8, 2.5f), new PointF(8, 13.5f), new PointF(4, 10), new PointF(1, 10) });
                        if (i == Glyph.Sound) { g.DrawArc(p, 7.5f, 5, 4, 6, -65, 130); g.DrawArc(p, 7, 2.5f, 8, 11, -60, 120); }
                        else { g.DrawLine(p, 10.5f, 6, 14.5f, 10); g.DrawLine(p, 14.5f, 6, 10.5f, 10); }
                        break;
                    case Glyph.Expand:
                        g.DrawLines(p, new[] { new PointF(9.5f, 2.5f), new PointF(13.5f, 2.5f), new PointF(13.5f, 6.5f) }); g.DrawLine(p, 13.5f, 2.5f, 9.5f, 6.5f);
                        g.DrawLines(p, new[] { new PointF(6.5f, 13.5f), new PointF(2.5f, 13.5f), new PointF(2.5f, 9.5f) }); g.DrawLine(p, 2.5f, 13.5f, 6.5f, 9.5f);
                        break;
                    case Glyph.Gear:
                        g.DrawEllipse(p, 5.7f, 5.7f, 4.6f, 4.6f);
                        var t = Enumerable.Range(0, 32).Select(n =>
                        {
                            var a = (n + .5) * Math.PI / 16; var q = n % 4 < 2 ? 7.0 : 5.2;
                            return new PointF((float)(8 + q * Math.Cos(a)), (float)(8 + q * Math.Sin(a)));
                        }).ToArray();
                        g.DrawPolygon(p, t);
                        break;
                    case Glyph.Search: g.DrawEllipse(p, 2, 2, 9, 9); g.DrawLine(p, 10, 10, 14, 14); break;
                    case Glyph.Radio:
                        using (var r = Round(new RectangleF(1.5f, 5.5f, 13, 9), 1.6f)) g.DrawPath(p, r);
                        g.DrawLine(p, 4, 5.3f, 12, 1.5f); g.DrawEllipse(p, 8.6f, 7.8f, 4, 4); g.DrawLine(p, 4, 8.5f, 6.3f, 8.5f); g.DrawLine(p, 4, 11.3f, 6.3f, 11.3f);
                        break;
                    case Glyph.Sun:
                        g.DrawEllipse(p, 5, 5, 6, 6);
                        for (int n = 0; n < 8; n++) { var a = n * Math.PI / 4; g.DrawLine(p, (float)(8 + 5.2 * Math.Cos(a)), (float)(8 + 5.2 * Math.Sin(a)), (float)(8 + 7 * Math.Cos(a)), (float)(8 + 7 * Math.Sin(a))); }
                        break;
                    case Glyph.Moon:
                        using (var m = new GraphicsPath()) { m.AddArc(2, 2, 12, 12, 11.4f, 247.2f); m.AddArc(5.5f, .5f, 10, 10, 222.6f, -175.2f); m.CloseFigure(); g.DrawPath(p, m); }
                        break;
                    case Glyph.Note:
                        g.FillEllipse(b, 1.5f, 10.3f, 5, 4); g.FillEllipse(b, 9, 8.8f, 5, 4);
                        g.DrawLine(p, 5.8f, 12, 5.8f, 3.5f); g.DrawLine(p, 13.3f, 10.5f, 13.3f, 2);
                        g.FillPolygon(b, new[] { new PointF(5.1f, 3.2f), new PointF(14, 1.2f), new PointF(14, 4), new PointF(5.1f, 6) });
                        break;
                }
            g.Restore(st);
        }
    }

    enum Glyph { None, Up, Down, Minus, Plus, Sound, Muted, Gear, Expand, Search, Radio, Sun, Moon, Note, Pause, Play }
    enum Look { Normal, Accent, Coral, Blue }

    // Basis fuer selbst gezeichnete Elemente: flackerfrei, Ecken in der Farbe des Hintergrunds
    class Drawn : Control
    {
        protected bool over, down;
        public Drawn()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Ui.Back)) e.Graphics.FillRectangle(b, ClientRectangle);
        }
        protected override void OnMouseEnter(EventArgs e) { over = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { over = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    }

    class PillButton : Drawn
    {
        public Glyph Icon;
        public Look Look;
        public bool Alert;
        public PillButton()
        {
            // nimmt keinen Fokus (Tasten bleiben bei der Senderliste), schnelle Klicks zaehlen einzeln
            SetStyle(ControlStyles.Selectable | ControlStyles.StandardDoubleClick, false);
            TabStop = false;
            Cursor = Cursors.Hand;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Color a = Ui.Card, b = Ui.Card, line = Ui.Border, fg = Ui.Text;
            var look = Look;
            if (Ui.Dark && look != Look.Accent) look = Look.Normal; // im dunklen Design bleibt nur ein Akzent
            if (look == Look.Accent) { a = Ui.AccentA; b = Ui.AccentB; }
            if (look == Look.Coral) { a = Ui.Coral[0]; b = Ui.Coral[1]; }
            if (look == Look.Blue) { a = Ui.Blue[0]; b = Ui.Blue[1]; }
            if (look != Look.Normal) { fg = Ui.OnAccent; line = b; }
            if (over && Enabled)
            {
                if (look == Look.Normal) a = b = Ui.Hover;
                else { a = ControlPaint.Light(a, Ui.Dark ? .5f : .25f); b = ControlPaint.Light(b, Ui.Dark ? .5f : .25f); }
            }
            if (Alert) fg = Ui.Dark ? Color.FromArgb(0xff, 0x8f, 0x86) : Color.FromArgb(0xc0, 0x39, 0x2b);
            if (!Enabled) fg = Ui.Dim;
            var r = new Rectangle(0, 0, Width, Height);
            if (down && Enabled) r.Inflate(-1, -1);
            Ui.Box(g, r, Ui.S(9), a, b, line);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
            var tw = Text == "" ? 0 : Ui.TextWidth(g, Text, Font);
            int iw = Icon == Glyph.None ? 0 : Ui.S(15), gap = iw > 0 && tw > 0 ? Ui.S(8) : 0;
            var x = Math.Max(Ui.S(6), (Width - tw - iw - gap) / 2);
            Ui.Draw(g, Icon, x, (Height - iw) / 2f, iw, fg);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x + iw + gap, 0, Width - x - iw - gap - Ui.S(2), Height - 1), fg, flags);
        }
    }

    // Lautstaerkeregler: anzeigen, anklicken, ziehen
    class VolumeBar : Drawn
    {
        int value;
        bool muted;
        public event Action<int> Changed;
        public VolumeBar() { SetStyle(ControlStyles.Selectable, false); Cursor = Cursors.Hand; }
        public void Set(int v, bool m) { value = v; muted = m; Invalidate(); }
        int Knob { get { return Ui.S(16); } }
        int TrackW { get { return Width - Ui.S(38) - Knob; } }
        void Pick(int x)
        {
            var v = (int)Math.Round(100.0 * (x - Knob / 2) / Math.Max(1, TrackW));
            if (Changed != null) Changed(Math.Max(0, Math.Min(100, v)));
        }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) Pick(e.X); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (e.Button == MouseButtons.Left) Pick(e.X); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            int k = Knob, h = Ui.S(8);
            float x = k / 2f + TrackW * value / 100f;
            Bar(g, new RectangleF(k / 2f - h / 2f, (Height - h) / 2f, TrackW + h, h), value, muted, Ui.Track, Ui.Border);
            var c = muted ? Ui.Dim : Ui.AccentB;
            Ui.Box(g, new RectangleF(x - k / 2f, (Height - k) / 2f, k, k), k / 2f, Ui.Dark ? c : Color.White, Ui.Dark ? c : Color.White, c);
            using (var f = Ui.F(15))
                TextRenderer.DrawText(g, value.ToString(), f, new Rectangle(Width - Ui.S(34), 0, Ui.S(34), Height - 1), muted ? Ui.Dim : Ui.Text, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
        // Balken mit gefuelltem Anteil, auch fuer die Einblendung im Vollbild
        public static void Bar(Graphics g, RectangleF r, int value, bool muted, Color track, Color border)
        {
            Ui.Box(g, r, r.Height / 2, track, track, border);
            if (value <= 0) return;
            var c = muted ? Ui.Dim : Ui.AccentA;
            Ui.Box(g, new RectangleF(r.X, r.Y, Math.Max(r.Height, r.Width * value / 100f), r.Height), r.Height / 2, c, muted ? c : Ui.AccentB, muted ? c : Ui.AccentB);
        }
    }

    // Einblendung als Glasflaeche ueber dem Bild. Das Bild dahinter wird laufend
    // abgegriffen und weichgezeichnet. Das Fenster nimmt weder Fokus noch Klicks an.
    abstract class GlassForm : Form
    {
        const int Fade = 300; // ms
        protected int Hold = 1700; // Anzeigedauer in ms, 0 = bis Off()
        bool live;
        DateTime shown;
        Bitmap behind; // weichgezeichneter Hintergrund
        readonly System.Windows.Forms.Timer beat = new System.Windows.Forms.Timer { Interval = 50 };
        static int Pad { get { return Ui.S(16); } } // Platz fuer den Schatten

        protected GlassForm(int width, int height)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(Ui.S(width) + 2 * Pad, Ui.S(height) + 2 * Pad);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            beat.Tick += (s, e) => Step();
        }
        // Falls das Fenster doch einmal den Fokus bekommt: Tasten gehoeren dem Hauptfenster
        protected override bool ProcessCmdKey(ref Message msg, Keys k)
        {
            var main = Owner as MainForm;
            return main != null && main.HandleKey(ref msg, k) || base.ProcessCmdKey(ref msg, k);
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        // Alt+F4 meint immer das Hauptfenster, die Einblendung selbst wird nie geschlossen
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; if (Owner != null) Owner.Close(); }
            base.OnFormClosing(e);
        }
        protected override CreateParams CreateParams
        {
            get
            {
                var c = base.CreateParams;
                c.ExStyle |= 0x08000000 | 0x80; // NOACTIVATE, TOOLWINDOW
                if (Win.IsWindows) c.ExStyle |= 0x80000 | 0x20; // LAYERED, TRANSPARENT: echte Transparenz, Klicks gehen durch
                return c;
            }
        }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // Fenster vom Abgreifen ausnehmen (ab Windows 10 2004), sonst bleibt es beim Standbild vom Einblenden
            try { live = Win.IsWindows && Win.SetWindowDisplayAffinity(Handle, 0x11); } catch (Exception) { live = false; }
        }

        protected void Pop(Form owner, Point at)
        {
            shown = DateTime.UtcNow;
            Location = at;
            if (!Visible) { Grab(); Show(owner); }
            Present();
            beat.Start();
        }
        public void Off() { beat.Stop(); if (Visible) Hide(); }

        void Step()
        {
            if (Hold > 0 && (DateTime.UtcNow - shown).TotalMilliseconds > Hold + Fade) { Off(); return; }
            if (live) Grab();
            Present();
        }

        void Grab()
        {
            try
            {
                int w = Math.Max(2, Width / 14), h = Math.Max(2, Height / 14);
                using (var full = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
                {
                    using (var g = Graphics.FromImage(full)) g.CopyFromScreen(Location, Point.Empty, Size);
                    var b = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    using (var g = Graphics.FromImage(b)) { g.InterpolationMode = InterpolationMode.HighQualityBilinear; g.PixelOffsetMode = PixelOffsetMode.Half; g.DrawImage(full, new Rectangle(0, 0, w, h)); }
                    if (behind != null) behind.Dispose();
                    behind = b;
                    if (!Win.IsWindows) { if (BackgroundImage != null) BackgroundImage.Dispose(); BackgroundImage = new Bitmap(full); }
                }
            }
            catch (Exception) { /* z. B. gesperrter Bildschirm: dann nur getoentes Glas */ }
        }

        void Present()
        {
            if (!Win.IsWindows) { Invalidate(); return; }
            if (!IsHandleCreated) return;
            var over = (DateTime.UtcNow - shown).TotalMilliseconds - Hold;
            var alpha = (byte)(over <= 0 || Hold == 0 ? 255 : Math.Max(0, 255 - 255 * over / Fade));
            using (var b = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (var g = Graphics.FromImage(b)) Glass(g);
                IntPtr screen = Win.GetDC(IntPtr.Zero), dc = Win.CreateCompatibleDC(screen), bmp = b.GetHbitmap(Color.FromArgb(0)), old = Win.SelectObject(dc, bmp);
                try
                {
                    Win.POINT pos = new Win.POINT { X = Left, Y = Top }, src = new Win.POINT();
                    var size = new Win.POINT { X = Width, Y = Height };
                    var f = new Win.BLEND { Alpha = alpha, Format = 1 };
                    Win.UpdateLayeredWindow(Handle, screen, ref pos, ref size, dc, ref src, 0, ref f, 2);
                }
                finally { Win.SelectObject(dc, old); Win.DeleteObject(bmp); Win.DeleteDC(dc); Win.ReleaseDC(IntPtr.Zero, screen); }
            }
        }
        protected override void OnPaint(PaintEventArgs e) { if (!Win.IsWindows) Glass(e.Graphics); }

        void Glass(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var r = new RectangleF(Pad, Pad, Width - 2 * Pad, Height - 2 * Pad);
            float rad = Ui.S(22);
            for (int i = 1; i <= 8; i++)
            {
                var o = i * Pad / 9f;
                using (var p = Ui.Round(new RectangleF(r.X - o, r.Y - o + Ui.S(3), r.Width + 2 * o, r.Height + 2 * o), rad + o))
                using (var b = new SolidBrush(Color.FromArgb(9, 0, 0, 0))) g.FillPath(b, p);
            }
            using (var p = Ui.Round(r, rad))
            {
                if (behind != null)
                    using (var t = new TextureBrush(Blurred(), WrapMode.Clamp)) g.FillPath(t, p); // gefuellt statt beschnitten: glatte Ecken
                using (var b = new SolidBrush(Color.FromArgb(behind != null ? 96 : 170, 18, 22, 32))) g.FillPath(b, p);
                using (var b = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2), Color.FromArgb(74, Color.White), Color.FromArgb(8, Color.White), 90f)) g.FillPath(b, p);
                using (var b = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2), Color.FromArgb(190, Color.White), Color.FromArgb(60, Color.White), 90f))
                using (var pen = new Pen(b, 1.3f * Ui.Scale)) g.DrawPath(pen, p);
            }
            Content(g, r);
        }
        protected abstract void Content(Graphics g, RectangleF r);

        protected static void Label(Graphics g, string s, float px, RectangleF t, StringAlignment align, Color c)
        {
            using (var f = Ui.F(px, FontStyle.Bold))
            using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = align, LineAlignment = StringAlignment.Center })
            using (var b = new SolidBrush(c))
            using (var sh = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
            {
                g.DrawString(s, f, sh, new RectangleF(t.X, t.Y + 1.5f * Ui.Scale, t.Width, t.Height), sf);
                g.DrawString(s, f, b, t, sf);
            }
        }

        Bitmap big;
        Bitmap Blurred()
        {
            if (big == null) big = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(big))
            using (var ia = new System.Drawing.Imaging.ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(behind, new Rectangle(0, 0, Width, Height), 0, 0, behind.Width, behind.Height, GraphicsUnit.Pixel, ia);
            }
            return big;
        }
    }

    class VolumeOverlay : GlassForm
    {
        int value;
        bool muted;
        public VolumeOverlay() : base(480, 80) { }
        public void Pop(Form owner, Rectangle over, int v, bool m)
        {
            value = v; muted = m;
            Pop(owner, new Point(over.X + (over.Width - Width) / 2, over.Bottom - Height - Math.Max(Ui.S(20), over.Height / 14)));
        }
        protected override void Content(Graphics g, RectangleF r)
        {
            var fg = muted ? Color.FromArgb(0xff, 0xa0, 0x98) : Color.White;
            float k = Ui.S(32), h = Ui.S(14), my = r.Y + r.Height / 2;
            Ui.Draw(g, muted ? Glyph.Muted : Glyph.Sound, r.X + Ui.S(24), my - k / 2, k, fg);
            VolumeBar.Bar(g, new RectangleF(r.X + Ui.S(76), my - h / 2, r.Width - Ui.S(76 + 104), h), value, muted, Color.FromArgb(70, Color.White), Color.FromArgb(50, Color.White));
            Label(g, muted ? "Aus" : value + " %", 25, new RectangleF(r.Right - Ui.S(112), r.Y, Ui.S(94), r.Height), StringAlignment.Far, fg);
        }
    }

    // Pausezeichen mit laufender Uhr, bleibt bis zum Weiterschauen stehen
    class PauseOverlay : GlassForm
    {
        string time = "";
        public PauseOverlay() : base(300, 84) { Hold = 0; }
        public void Pop(Form owner, Rectangle over, bool top, string t)
        {
            time = t;
            Pop(owner, new Point(over.X + (over.Width - Width) / 2, top ? over.Y + Ui.S(8) : over.Y + (over.Height - Height) / 2));
        }
        protected override void Content(Graphics g, RectangleF r)
        {
            float k = Ui.S(36), my = r.Y + r.Height / 2;
            Ui.Draw(g, Glyph.Pause, r.X + Ui.S(26), my - k / 2, k, Color.White);
            Label(g, "Pause", 25, new RectangleF(r.X + Ui.S(74), r.Y, Ui.S(110), r.Height), StringAlignment.Near, Color.White);
            Label(g, time, 25, new RectangleF(r.Right - Ui.S(122), r.Y, Ui.S(104), r.Height), StringAlignment.Far, Color.White);
        }
    }

    // Umschalter Favoriten | TV | Radio
    class Segments : Drawn
    {
        readonly string[] names;
        int selected;
        public event Action<int> Picked;
        public Segments(params string[] n) { names = n; SetStyle(ControlStyles.Selectable, false); Cursor = Cursors.Hand; }
        public int Selected { set { selected = value; Invalidate(); } }
        public void Pick(int i) { if (Picked != null) Picked(i); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location) && Picked != null) Picked(Math.Min(names.Length - 1, e.X * names.Length / Width));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Ui.Box(g, ClientRectangle, Height / 2f, Ui.Track, Ui.Track, Ui.Border);
            float w = (Width - Ui.S(6)) / (float)names.Length;
            for (int i = 0; i < names.Length; i++)
            {
                var r = new RectangleF(Ui.S(3) + i * w, Ui.S(3), w, Height - Ui.S(6));
                if (i == selected) Ui.Box(g, r, r.Height / 2, Ui.AccentA, Ui.AccentB, Ui.AccentB);
                using (var f = Ui.F(15, i == selected ? FontStyle.Bold : FontStyle.Regular))
                    TextRenderer.DrawText(g, names[i], f, Rectangle.Round(r), i == selected ? Ui.OnAccent : Ui.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }
    }

    class SearchBox : Drawn
    {
        readonly Label hint;
        public readonly TextBox Box = new TextBox { BorderStyle = BorderStyle.None, TabStop = false };
        public SearchBox()
        {
            Box.Font = Ui.F(16);
            // eigener Hinweistext, der von Windows ist im dunklen Design kaum lesbar
            hint = new Label { Text = "Sender suchen …", Font = Box.Font, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft, Cursor = Cursors.IBeam };
            hint.Click += (s, e) => Box.Focus();
            EventHandler show = (s, e) => hint.Visible = Box.Text == "" && !Box.Focused;
            Box.TextChanged += show; Box.GotFocus += show; Box.LostFocus += show;
            Controls.Add(hint);
            Controls.Add(Box);
            Cursor = Cursors.IBeam;
            Click += (s, e) => Box.Focus();
            Theme();
        }
        public void Theme() { Box.BackColor = hint.BackColor = Ui.Card; Box.ForeColor = Ui.Text; hint.ForeColor = Ui.Dim; }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            Box.SetBounds(Ui.S(38), (Height - Box.Height) / 2, Math.Max(10, Width - Ui.S(50)), Box.Height);
            hint.SetBounds(Ui.S(35), Ui.S(4), Math.Max(10, Width - Ui.S(44)), Height - Ui.S(8));
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Ui.Box(e.Graphics, ClientRectangle, Ui.S(9), Ui.Card, Ui.Card, Ui.Border);
            Ui.Draw(e.Graphics, Glyph.Search, Ui.S(14), (Height - Ui.S(15)) / 2f, Ui.S(15), Ui.Dim);
        }
    }

    // Kopfzeile: Schriftzug bzw. laufender Sender
    class HeadText : Drawn
    {
        public bool Brand, Radio;
        public Image Mark;
        public HeadText() { SetStyle(ControlStyles.Selectable, false); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
            if (Brand)
            {
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                int z = Ui.S(38), tx = Ui.S(14);
                if (Mark != null) { g.DrawImage(Mark, new Rectangle(tx, (Height - z) / 2, z, z)); tx += z + Ui.S(8); }
                // Schriftzug im Verlauf des Logos, im dunklen Design mit hellerem Violett
                using (var f = Ui.F(23, FontStyle.Bold))
                using (var b = new LinearGradientBrush(new RectangleF(tx, 0, Ui.S(122), Math.Max(1, Height)), Color.Red, Color.Blue, 0f) { WrapMode = WrapMode.TileFlipX })
                using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                {
                    b.InterpolationColors = new ColorBlend
                    {
                        Positions = new[] { 0f, .45f, 1f },
                        Colors = Ui.Dark ? new[] { Color.FromArgb(0xff, 0x6b, 0x68), Color.FromArgb(0xff, 0xa8, 0x45), Color.FromArgb(0xc3, 0x8f, 0xf0) }
                            : new[] { Color.FromArgb(0xe8, 0x4f, 0x50), Color.FromArgb(0xdb, 0x7a, 0x1c), Color.FromArgb(0x6b, 0x2b, 0x86) }
                    };
                    g.DrawString(Text, f, b, new RectangleF(tx, 0, Width - tx, Height), sf);
                }
                return;
            }
            var m = Regex.Match(Text, @"^(\d+)   (.*)$");
            int x = Ui.S(16);
            using (var f1 = Ui.F(21))
            using (var f2 = Ui.F(21, FontStyle.Bold))
            {
                var name = Text;
                if (m.Success)
                {
                    TextRenderer.DrawText(g, m.Groups[1].Value, f1, new Rectangle(x, 0, Width, Height), Ui.Dim, flags);
                    x += Ui.TextWidth(g, m.Groups[1].Value, f1) + Ui.S(16);
                    name = m.Groups[2].Value;
                }
                TextRenderer.DrawText(g, name, f2, new Rectangle(x, 0, Math.Max(1, Width - x - Ui.S(40)), Height), Ui.Text, flags);
                if (Radio) Ui.Draw(g, Glyph.Radio, Math.Min(Width - Ui.S(30), x + Ui.TextWidth(g, name, f2) + Ui.S(12)), (Height - Ui.S(19)) / 2f, Ui.S(19), Ui.Dim);
            }
        }
    }

    class VideoPanel : Panel
    {
        public string Title = "", Message = "";
        Bitmap logo, stage;
        bool cinema, radio, playing;
        int phase;
        RectangleF bars;
        readonly System.Windows.Forms.Timer beat = new System.Windows.Forms.Timer { Interval = 90 };

        // Fernsehen: schwarzer Hintergrund, damit es beim Umschalten nicht hell aufblitzt
        public bool Cinema { set { if (cinema != value) { cinema = value; Redraw(); } } }
        public bool Radio { set { if (radio != value) { radio = value; Redraw(); } } }
        public bool Playing { set { if (playing == value) return; playing = value; beat.Enabled = value; Invalidate(); } }
        public Bitmap Logo
        {
            get { return logo; }
            set { if (logo == value) return; if (logo != null) logo.Dispose(); logo = value; Redraw(); }
        }
        public VideoPanel()
        {
            BackColor = Color.Black; ResizeRedraw = true; DoubleBuffered = true;
            beat.Tick += (s, e) => { phase++; if (Visible && !bars.IsEmpty) Invalidate(Rectangle.Inflate(Rectangle.Round(bars), 3, 3)); };
        }
        public void Redraw() { if (stage != null) stage.Dispose(); stage = null; Invalidate(); }
        public void Show(string title, string msg)
        {
            if (Title == title && Message == msg) return;
            Title = title; Message = msg; Redraw();
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 2 || Height < 2) return;
            if (stage == null || stage.Size != ClientSize)
            {
                if (stage != null) stage.Dispose();
                stage = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                bars = RectangleF.Empty;
                using (var g = Graphics.FromImage(stage)) Compose(g);
            }
            e.Graphics.DrawImage(stage, new Rectangle(0, 0, Width, Height), 0, 0, Width, Height, GraphicsUnit.Pixel);
            if (!bars.IsEmpty) DrawBars(e.Graphics);
        }

        void Compose(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            g.Clear(cinema ? Color.Black : Ui.Back);
            var card = radio && Message.Length < 40;
            if (!cinema) Glow(g);
            if (card) { Card(g); return; }
            var fg = cinema ? Color.White : Ui.Text;
            var dim = cinema ? Color.FromArgb(0xa8, 0xb0, 0xb5) : Ui.Dim;
            using (var f1 = Ui.F(38, FontStyle.Bold))
            using (var f2 = Ui.F(19))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center })
            using (var b1 = new SolidBrush(fg))
            using (var b2 = new SolidBrush(dim))
            {
                int pad = Ui.S(30), w = Math.Max(10, Width - 2 * pad);
                var h1 = g.MeasureString(Title, f1, w, sf).Height;
                float y = Math.Max(10, Height / 2f - h1);
                g.DrawString(Title, f1, b1, new RectangleF(pad, y, w, h1 + 4), sf);
                g.DrawString(Message, f2, b2, new RectangleF(pad, y + h1 + Ui.S(14), w, Height), sf);
            }
        }

        // Weicher Farbschein hinter der Karte, Farben kommen aus dem Senderlogo
        void Glow(Graphics g)
        {
            var c = new List<Color> { Rgb(0xff8a75), Rgb(0x6cc6ea), Rgb(0xffd06b), Rgb(0xb3a4ee) };
            if (Ui.Dark) c = new List<Color> { Rgb(0x2aa56a), Rgb(0x2f6fae) };
            if (logo != null) { var l = LogoColors(logo); for (int i = 0; i < l.Count; i++) c[i] = l[i]; if (Ui.Dark && l.Count == 1) c[1] = l[0]; }
            float r = Math.Min(Width * .30f, Height * .46f), dx = r * .62f, dy = r * .42f, mx = Width / 2f, my = Height / 2f;
            int al = Ui.Dark ? 120 : 135;
            if (Ui.Dark) { Spot(g, mx - dx, my - dy, r * 1.15f, c[0], al); Spot(g, mx + dx, my + dy, r * 1.1f, c[1], al); }
            else { Spot(g, mx - dx, my - dy, r, c[0], al); Spot(g, mx + dx, my - dy, r, c[1], al); Spot(g, mx - dx, my + dy, r, c[2], al); Spot(g, mx + dx, my + dy, r, c[3], al); }
        }
        static Color Rgb(int v) { return Color.FromArgb(255, Color.FromArgb(v)); }

        static void Spot(Graphics g, float x, float y, float r, Color c, int alpha)
        {
            using (var p = new GraphicsPath())
            {
                p.AddEllipse(x - r, y - r, 2 * r, 2 * r);
                using (var b = new PathGradientBrush(p))
                {
                    const int n = 12;
                    var cb = new ColorBlend(n + 1);
                    for (int i = 0; i <= n; i++)
                    {
                        var t = i / (float)n; // 0 = Rand, 1 = Mitte
                        cb.Positions[i] = t;
                        cb.Colors[i] = Color.FromArgb((int)(alpha * t * t * (3 - 2 * t)), c);
                    }
                    b.InterpolationColors = cb;
                    g.FillPath(b, p);
                }
            }
        }

        // Bis zu zwei kraeftige, deutlich verschiedene Farbtoene des Logos
        static List<Color> LogoColors(Bitmap img)
        {
            var sum = new double[12, 4];
            using (var s = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(s)) g.DrawImage(img, 0, 0, 32, 32);
                for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 32; x++)
                    {
                        var c = s.GetPixel(x, y);
                        double sat = (Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B))) / 255.0;
                        if (c.A < 128 || sat < .25) continue;
                        int k = (int)(c.GetHue() / 30) % 12;
                        sum[k, 0] += sat; sum[k, 1] += c.R * sat; sum[k, 2] += c.G * sat; sum[k, 3] += c.B * sat;
                    }
            }
            var l = new List<Color>();
            int first = -1;
            foreach (var k in Enumerable.Range(0, 12).Where(i => sum[i, 0] > 4).OrderByDescending(i => sum[i, 0]))
            {
                if (first >= 0) { var d = Math.Abs(k - first); if (Math.Min(d, 12 - d) < 2) continue; }
                l.Add(Color.FromArgb((int)(sum[k, 1] / sum[k, 0]), (int)(sum[k, 2] / sum[k, 0]), (int)(sum[k, 3] / sum[k, 0])));
                if (first >= 0) break;
                first = k;
            }
            return l;
        }

        void Card(Graphics g)
        {
            float k = Math.Max(.5f, Math.Min(1.7f, Height / (620f * Ui.Scale))) * Ui.Scale;
            float w = 350 * k, h = 362 * k, x = (Width - w) / 2, y = (Height - h) / 2;
            var r = new RectangleF(x, y, w, h);
            for (int i = 7; i > 0; i--)
                using (var p = Ui.Round(new RectangleF(x - i * k, y - i * k + 5 * k, w + 2 * i * k, h + 2 * i * k), (18 + i) * k))
                using (var b = new SolidBrush(Color.FromArgb(Ui.Dark ? 12 : 5, Ui.Dark ? Color.Black : Rgb(0x3a4a78)))) g.FillPath(b, p);
            using (var p = Ui.Round(r, 18 * k))
            using (var b = new LinearGradientBrush(new RectangleF(x - 1, y - 1, w + 2, h + 2), Color.FromArgb(Ui.Dark ? 38 : 200, Color.White), Color.FromArgb(Ui.Dark ? 18 : 120, Color.White), 60f))
            using (var pen = new Pen(Color.FromArgb(Ui.Dark ? 60 : 230, Color.White), 1.4f * k)) { g.FillPath(b, p); g.DrawPath(pen, p); }

            var top = new RectangleF(x + 22 * k, y + 22 * k, w - 44 * k, 188 * k);
            if (logo != null)
            {
                using (var p = Ui.Round(top, 11 * k))
                using (var b = new SolidBrush(Rgb(0xfdfdfd))) g.FillPath(b, p);
                float pad = 24 * k, z = Math.Min(3.2f * k, Math.Min((top.Width - 2 * pad) / logo.Width, (top.Height - 2 * pad) / logo.Height));
                g.DrawImage(logo, top.X + (top.Width - logo.Width * z) / 2, top.Y + (top.Height - logo.Height * z) / 2, logo.Width * z, logo.Height * z);
            }
            else Ui.Draw(g, Glyph.Radio, x + w / 2 - 52 * k, top.Y + 40 * k, 104 * k, Ui.Dark ? Ui.AccentA : Ui.AccentB);

            using (var sf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            using (var b1 = new SolidBrush(Ui.Text))
            using (var b2 = new SolidBrush(Ui.Dim))
            {
                float px = 32;
                for (; px > 18; px -= 2)
                    using (var f = new Font("Segoe UI", px * k, FontStyle.Bold, GraphicsUnit.Pixel)) if (g.MeasureString(Title, f).Width < w - 30 * k) break;
                using (var f = new Font("Segoe UI", px * k, FontStyle.Bold, GraphicsUnit.Pixel)) g.DrawString(Title, f, b1, new RectangleF(x + 12 * k, y + 224 * k, w - 24 * k, 48 * k), sf);
                using (var f = new Font("Segoe UI", 17 * k, GraphicsUnit.Pixel)) g.DrawString(Message, f, b2, new RectangleF(x + 12 * k, y + 272 * k, w - 24 * k, 28 * k), sf);
            }
            if (!Ui.Dark)
            {
                Note(g, x + 40 * k, y + 290 * k, 30 * k, -12, Rgb(0xef6f5c));
                Note(g, x + w - 68 * k, y + 286 * k, 28 * k, 12, Rgb(0xf0a92e));
                Spark(g, x + 32 * k, y + 262 * k, 5 * k, Rgb(0xf0a92e)); Spark(g, x + w - 32 * k, y + 266 * k, 6 * k, Rgb(0x35b0a0)); Spark(g, x + 78 * k, y + 336 * k, 5 * k, Rgb(0x4aa8dc));
            }
            bars = new RectangleF(x + w / 2 - 52 * k, y + 306 * k, 104 * k, 32 * k);
        }

        static void Note(Graphics g, float x, float y, float s, float angle, Color c)
        {
            var st = g.Save();
            g.TranslateTransform(x + s / 2, y + s / 2); g.RotateTransform(angle);
            Ui.Draw(g, Glyph.Note, -s / 2, -s / 2, s, c);
            g.Restore(st);
        }
        static void Spark(Graphics g, float x, float y, float s, Color c)
        {
            using (var p = new Pen(c, s / 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) { g.DrawLine(p, x - s, y, x + s, y); g.DrawLine(p, x, y - s, x, y + s); }
        }

        // Schmuck, kein Messwert: bewegt sich nur, solange Ton laeuft
        void DrawBars(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            const int n = 13;
            float step = bars.Width / n, th = step * .42f;
            for (int i = 0; i < n; i++)
            {
                double env = Math.Sin((i + .5) / n * Math.PI);
                double v = playing ? .25 + .75 * Math.Abs(Math.Sin(phase * .33 + i * 1.7) * Math.Cos(phase * .13 + i * .9)) : .16;
                float h = Math.Max(th, (float)(bars.Height * env * v)), x = bars.X + (i + .5f) * step;
                var c = Ui.Dark ? Color.White : i < 4 ? Rgb(0x9a7fd6) : i < 9 ? Rgb(0xef6f5c) : Rgb(0xf0a92e);
                using (var p = new Pen(c, th) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(p, x, bars.Y + (bars.Height - h) / 2, x, bars.Y + (bars.Height + h) / 2 + .1f);
            }
        }
    }

    // Senderliste als Karten mit eigener Bildlaufleiste
    class ChannelList : Drawn
    {
        public readonly List<Channel> Items = new List<Channel>();
        public Channel Playing;
        public int Pointed = -1; // Auswahlrahmen der Fernbedienung
        int scroll, hover = -1, grab = -1, grabScroll;
        bool dragged;
        static int Row { get { return Ui.S(48); } }
        static int BarW { get { return Ui.S(16); } }
        int Total { get { return Items.Count * Row + Ui.S(6); } }
        int MaxScroll { get { return Math.Max(0, Total - Height); } }

        public void Changed() { hover = -1; ScrollTo(scroll); Invalidate(); }
        void ScrollTo(int v) { scroll = Math.Max(0, Math.Min(MaxScroll, v)); Invalidate(); }
        public void Reveal(int i)
        {
            if (i >= 0)
            {
                if (i * Row < scroll) scroll = i * Row;
                else if ((i + 1) * Row + Ui.S(6) > scroll + Height) scroll = (i + 1) * Row + Ui.S(6) - Height;
            }
            ScrollTo(scroll);
        }
        public int IndexFromPoint(Point p)
        {
            if (dragged || p.X >= Width - BarW || p.X < 0 || p.Y < 0 || p.Y >= Height) return -1;
            var i = (p.Y + scroll) / Row;
            return i < Items.Count ? i : -1;
        }
        public bool OnStar(int x) { return x > Width - BarW - Ui.S(44); }

        Rectangle Thumb()
        {
            if (MaxScroll == 0) return Rectangle.Empty;
            int track = Height - Ui.S(8), h = Math.Max(Ui.S(40), (int)((long)track * Height / Total));
            return new Rectangle(Width - Ui.S(11), Ui.S(4) + (int)((long)(track - h) * scroll / MaxScroll), Ui.S(7), h);
        }
        protected override void OnResize(EventArgs e) { base.OnResize(e); ScrollTo(scroll); }
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var h = e as HandledMouseEventArgs;
            if (!ClientRectangle.Contains(PointToClient(Cursor.Position))) { base.OnMouseWheel(e); return; }
            ScrollTo(scroll - Math.Sign(e.Delta) * Row * 2);
            if (h != null) h.Handled = true;
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            Focus();
            dragged = false;
            var t = Thumb();
            if (e.Button == MouseButtons.Left && e.X >= Width - BarW && !t.IsEmpty)
            {
                dragged = true;
                if (e.Y < t.Top || e.Y > t.Bottom) ScrollTo((int)((long)MaxScroll * (e.Y - t.Height / 2) / Math.Max(1, Height - t.Height)));
                grab = e.Y; grabScroll = scroll;
            }
            base.OnMouseDown(e);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (grab >= 0) { ScrollTo(grabScroll + (int)((long)(e.Y - grab) * MaxScroll / Math.Max(1, Height - Ui.S(8) - Thumb().Height))); return; }
            var i = IndexFromPoint(e.Location);
            if (i != hover) { hover = i; Invalidate(); }
        }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); grab = -1; dragged = false; }
        protected override void OnMouseLeave(EventArgs e) { hover = -1; base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            using (var f = Ui.F(17))
            using (var fb = Ui.F(17, FontStyle.Bold))
            using (var nf = Ui.F(15))
                for (int i = scroll / Row; i < Items.Count && i * Row - scroll < Height; i++)
                {
                    var c = Items[i];
                    var on = c == Playing;
                    var r = new Rectangle(Ui.S(12), i * Row - scroll + Ui.S(3), Width - Ui.S(12) - BarW - Ui.S(2), Row - Ui.S(6));
                    var bg = i == hover || i == Pointed ? Ui.Hover : Ui.Card;
                    if (!Ui.Dark) using (var sp = Ui.Round(new RectangleF(r.X, r.Y + 1.5f, r.Width, r.Height), Ui.S(8))) using (var sb = new SolidBrush(Color.FromArgb(22, 40, 60, 120))) { g.SmoothingMode = SmoothingMode.AntiAlias; g.FillPath(sb, sp); }
                    Ui.Box(g, r, Ui.S(8), on ? Ui.AccentA : bg, on ? Ui.AccentB : bg, on ? Ui.AccentB : Ui.Border);
                    if (i == Pointed)
                        using (var cp = Ui.Round(new RectangleF(r.X - 1, r.Y - 1, r.Width + 2, r.Height + 2), Ui.S(9)))
                        using (var pen = new Pen(on ? Ui.Text : Ui.AccentA, 3f * Ui.Scale)) { g.SmoothingMode = SmoothingMode.AntiAlias; g.DrawPath(pen, cp); }
                    TextRenderer.DrawText(g, c.Number.ToString(), nf, new Rectangle(r.X + Ui.S(6), r.Y, Ui.S(32), r.Height), on ? Ui.OnAccent : Ui.Dim, flags | TextFormatFlags.Right);
                    TextRenderer.DrawText(g, c.Name, on ? fb : f, new Rectangle(r.X + Ui.S(50), r.Y, r.Width - Ui.S(50 + 40), r.Height), on ? Ui.OnAccent : Ui.Text, flags);
                    Ui.DrawStar(g, r.Right - Ui.S(21), r.Y + r.Height / 2f, Ui.S(7), c.Favorite, on && Ui.Dark ? Ui.OnAccent : c.Favorite ? (on ? Color.FromArgb(0xff, 0xd8, 0x5c) : Ui.Star) : on ? Ui.OnAccent : Ui.Dim);
                }
            var t = Thumb();
            if (!t.IsEmpty) Ui.Box(g, t, t.Width / 2f, grab >= 0 ? Ui.Dim : Ui.Border, grab >= 0 ? Ui.Dim : Ui.Border, grab >= 0 ? Ui.Dim : Ui.Border);
            if (Items.Count == 0)
                using (var f = Ui.F(15))
                    TextRenderer.DrawText(g, "Keine Sender in dieser Liste.\nFavoriten mit dem Stern hinzufügen.", f, new Rectangle(Ui.S(10), Ui.S(20), Width - Ui.S(20), Ui.S(80)), Ui.Dim, TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak);
        }
    }

    // Menuefarben passend zum Design
    class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Ui.Card; } }
        public override Color ImageMarginGradientBegin { get { return Ui.Card; } }
        public override Color ImageMarginGradientMiddle { get { return Ui.Card; } }
        public override Color ImageMarginGradientEnd { get { return Ui.Card; } }
        public override Color MenuItemSelected { get { return Ui.Hover; } }
        public override Color MenuItemBorder { get { return Ui.Border; } }
        public override Color MenuBorder { get { return Ui.Border; } }
        public override Color SeparatorDark { get { return Ui.Border; } }
        public override Color SeparatorLight { get { return Ui.Card; } }
        public override Color CheckBackground { get { return Ui.Dark ? Color.FromArgb(0x2f, 0x9e, 0x68) : Color.FromArgb(0xbf, 0xe8, 0xda); } }
        public override Color CheckSelectedBackground { get { return CheckBackground; } }
        public override Color ButtonSelectedBorder { get { return CheckBackground; } }
    }

    class MainForm : Form
    {
        // Versionsnummer kommt aus AssemblyVersion, 1.7.0.0 -> "1.7", 1.7.1.0 -> "1.7.1"
        static readonly Version Ver = typeof(MainForm).Assembly.GetName().Version;
        static readonly string Footer = "KabelTV · entwickelt von Lowtec zusammen mit Claude (Anthropic) · Version " + Ver.ToString(Ver.Build > 0 ? 3 : 2);
        List<Channel> all = new List<Channel>();
        readonly Panel head, side, bar;
        readonly Label footer;
        readonly HeadText now;
        readonly SearchBox searchBox;
        readonly VideoPanel video;
        readonly ChannelList list;
        readonly TextBox search;
        readonly Segments tabs;
        readonly PillButton mute, design;
        readonly VolumeBar volume;
        readonly VolumeOverlay overlay = new VolumeOverlay();
        readonly PauseOverlay pauseSign = new PauseOverlay();
        readonly PillButton pause, liveButton;
        const long Gb = 1024L * 1024 * 1024;
        static readonly TimeSpan PauseLimit = TimeSpan.FromMinutes(60);
        bool paused, liveShown;
        DateTime pausedAt;
        TimeSpan behind; // Rueckstand zum Livebild aus frueheren Pausen
        int pressed = -1;
        readonly System.Windows.Forms.Timer tick, tune, digitTimer;
        readonly ToolTip tip = new ToolTip();
        Player player;
        Channel current, pending;
        int tab; // 0 Favoriten, 1 TV, 2 Radio
        bool muted, full, closing, cursorHidden;
        string digits = "";
        int text; // gezeigte Teletextseite, 0 = aus
        FormWindowState oldState;
        Rectangle oldBounds;
        Point lastMouse;
        DateTime lastMove = DateTime.UtcNow, retryAt = DateTime.MaxValue;

        public MainForm()
        {
            Text = "KabelTV";
            StartPosition = FormStartPosition.CenterScreen;
            var screen = Screen.PrimaryScreen.WorkingArea; // bei kleinen Bildschirmen nicht ueberstehen
            ClientSize = new Size(Math.Min(Ui.S(1280), screen.Width - 20), Math.Min(Ui.S(740), screen.Height - 50));
            MinimumSize = new Size(Math.Min(Ui.S(1260), screen.Width), Math.Min(Ui.S(560), screen.Height));
            try { using (var i = typeof(MainForm).Assembly.GetManifestResourceStream("icon.ico")) Icon = new Icon(i); } // enthaelt auch die kleinen Groessen
            catch (Exception) { }

            // Kopfzeile
            head = new Panel { Dock = DockStyle.Top, Height = Ui.S(62), Padding = new Padding(0, Ui.S(4), 0, 1) };
            head.Paint += (s, e) =>
            {
                using (var b = new SolidBrush(Ui.Line)) e.Graphics.FillRectangle(b, 0, head.Height - 1, head.Width, 1);
                if (!Ui.Dark && head.Width > 0)
                    using (var b = new LinearGradientBrush(new Rectangle(-1, 0, head.Width + 2, 10), Color.FromArgb(0xff, 0xc4, 0x55), Color.FromArgb(0xff, 0x7a, 0x7d), 0f)) e.Graphics.FillRectangle(b, 0, 0, head.Width, Ui.S(4));
            };
            head.Resize += (s, e) => head.Invalidate();
            var logo = new HeadText { Text = "KABELTV", Brand = true, Dock = DockStyle.Left, Width = Ui.S(320) };
            try { using (var i = typeof(MainForm).Assembly.GetManifestResourceStream("logo.png")) using (var t = Image.FromStream(i)) logo.Mark = new Bitmap(t); }
            catch (Exception) { }
            now = new HeadText { Dock = DockStyle.Fill };
            var headRight = new Panel { Dock = DockStyle.Right, Width = Ui.S(256) };
            design = Ui.Btn("", 44, (s, e) => { Store.Design = Ui.Dark ? "hell" : "dunkel"; Store.SaveSettings(); ApplyTheme(); });
            design.Location = new Point(Ui.S(4), Ui.S(8));
            var manage = Ui.Btn("Einstellungen", 160, (s, e) => Manage(), Glyph.Gear);
            manage.Location = new Point(Ui.S(56), Ui.S(8));
            headRight.Controls.Add(design); headRight.Controls.Add(manage);
            head.Controls.Add(now); head.Controls.Add(logo); head.Controls.Add(headRight);

            // Senderliste
            side = new Panel { Dock = DockStyle.Left, Width = Ui.S(320), Padding = new Padding(0, 0, 1, 0) };
            side.Paint += (s, e) => { using (var b = new SolidBrush(Ui.Line)) e.Graphics.FillRectangle(b, side.Width - 1, 0, 1, side.Height); };
            list = new ChannelList { Dock = DockStyle.Fill };
            list.MouseDown += (s, e) => pressed = list.IndexFromPoint(e.Location);
            list.MouseUp += ListClick;
            var sideTop = new Panel { Dock = DockStyle.Top, Height = Ui.S(112) };
            tabs = new Segments("Favoriten", "TV", "Radio") { Bounds = new Rectangle(Ui.S(12), Ui.S(12), Ui.S(294), Ui.S(38)) };
            tabs.Picked += n => { search.Text = ""; SetTab(n); };
            searchBox = new SearchBox { Bounds = new Rectangle(Ui.S(12), Ui.S(60), Ui.S(294), Ui.S(40)) };
            search = searchBox.Box;
            search.TextChanged += (s, e) => Fill();
            sideTop.Controls.Add(tabs); sideTop.Controls.Add(searchBox);
            side.Controls.Add(list); side.Controls.Add(sideTop);

            // Bild und Bedienleiste
            video = new VideoPanel { Dock = DockStyle.Fill };
            video.MouseDoubleClick += (s, e) => { if (e.Button == MouseButtons.Left) ToggleFull(); };
            video.MouseUp += (s, e) => { if (e.Button == MouseButtons.Right) ShowTracks(Cursor.Position); };
            video.MouseDown += (s, e) => ActiveControl = list;

            bar = new Panel { Dock = DockStyle.Bottom, Height = Ui.S(56), Padding = new Padding(0, 1, 0, 0) };
            bar.Paint += (s, e) => { using (var b = new SolidBrush(Ui.Line)) e.Graphics.FillRectangle(b, 0, 0, bar.Width, 1); };
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(Ui.S(10), Ui.S(1), 0, 0) };
            flow.Controls.Add(Ui.Btn("Sender", 98, (s, e) => Zap(-1), Glyph.Up, Look.Coral));
            flow.Controls.Add(Ui.Btn("Sender", 98, (s, e) => Zap(1), Glyph.Down, Look.Blue));
            flow.Controls.Add(new Panel { Width = Ui.S(6), Height = 1 });
            var quieter = Ui.Btn("Leiser", 90, (s, e) => Vol(-5), Glyph.Minus);
            var louder = Ui.Btn("Lauter", 92, (s, e) => Vol(5), Glyph.Plus);
            volume = new VolumeBar { Width = Ui.S(170), Height = Ui.S(40), Margin = new Padding(Ui.S(4), Ui.S(6), Ui.S(8), Ui.S(4)) };
            volume.Set(Store.Volume, false);
            volume.Changed += v => { if (v != Store.Volume || muted) { Store.Volume = v; muted = false; AudioChanged(); } };
            flow.Controls.Add(quieter); flow.Controls.Add(volume); flow.Controls.Add(louder);
            // in schmalen Fenstern nur die Symbole + und - zeigen
            bar.Resize += (s, e) =>
            {
                var wide = bar.Width >= Ui.S(1230);
                quieter.Text = wide ? "Leiser" : ""; quieter.Width = Ui.S(wide ? 90 : 44);
                louder.Text = wide ? "Lauter" : ""; louder.Width = Ui.S(wide ? 92 : 44);
                volume.Width = Ui.S(wide ? 170 : 132);
                mute.Tag = pause.Tag = wide; // Beschriftung setzt Labels()
                mute.Width = Ui.S(wide ? 104 : 44); pause.Width = Ui.S(wide ? 92 : 44);
                Labels();
            };
            tip.SetToolTip(quieter, "Leiser (Pfeil links)"); tip.SetToolTip(louder, "Lauter (Pfeil rechts)");
            mute = Ui.Btn("Ton aus", 104, (s, e) => ToggleMute(), Glyph.Sound);
            flow.Controls.Add(mute);
            pause = Ui.Btn("Pause", 92, (s, e) => TogglePause(), Glyph.Pause);
            liveButton = Ui.Btn("Live", 58, (s, e) => GoLive(), Glyph.None, Look.Coral);
            liveButton.Visible = false;
            flow.Controls.Add(pause); flow.Controls.Add(liveButton);
            tip.SetToolTip(pause, "Pause und weiter (Leertaste), höchstens 60 Minuten");
            tip.SetToolTip(liveButton, "Zurück zum aktuellen Livebild (Taste L)");
            var fs = Ui.Btn("Vollbild", 112, (s, e) => ToggleFull(), Glyph.Expand, Look.Accent);
            var tr = Ui.Btn("Tonspur …", 98, null);
            tr.Click += (s, e) => ShowTracks(tr.PointToScreen(new Point(0, 0)));
            var right = new FlowLayoutPanel { Dock = DockStyle.Right, Width = Ui.S(312), WrapContents = false, Padding = new Padding(0, Ui.S(1), 0, 0) };
            var tx = Ui.Btn("Text", 60, (s, e) => ToggleText());
            tip.SetToolTip(tx, "Teletext ein/aus (Taste T), Seite mit den Zifferntasten wählen");
            right.Controls.Add(tx); right.Controls.Add(tr); right.Controls.Add(fs);
            bar.Controls.Add(flow); bar.Controls.Add(right);

            footer = new Label { Dock = DockStyle.Bottom, Height = Ui.S(24), Text = Footer, TextAlign = ContentAlignment.MiddleCenter, Font = Ui.F(12) };

            Controls.Add(video); Controls.Add(bar); Controls.Add(side); Controls.Add(footer); Controls.Add(head);

            tip.SetToolTip(fs, "Vollbild (Taste F oder Doppelklick ins Bild), zurück mit Esc");
            tip.SetToolTip(tr, "Andere Tonspur oder Untertitel wählen");
            tip.SetToolTip(manage, "Sender von der FRITZ!Box laden, sortieren, umbenennen");
            tip.SetToolTip(design, "Helles oder dunkles Design");
            ApplyTheme();
            if (Win.IsWindows) Microsoft.Win32.SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (Store.Design == "auto" && !closing && IsHandleCreated && Ui.WantDark("auto") != Ui.Dark) BeginInvoke((Action)ApplyTheme);
            };

            tick = new System.Windows.Forms.Timer { Interval = 250 };
            tick.Tick += (s, e) => Tick();
            // kurz warten, damit schnelles Durchzappen nicht jeden Sender einzeln anfordert
            tune = new System.Windows.Forms.Timer { Interval = 350 };
            tune.Tick += (s, e) => { tune.Stop(); if (pending != null) player.Play(pending); pending = null; };
            digitTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            digitTimer.Tick += (s, e) => GoNumber();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Ui.Caption(this);
        }

        void ApplyTheme()
        {
            Ui.Apply(Ui.WantDark(Store.Design));
            BackColor = Ui.Back;
            head.BackColor = Ui.Head; side.BackColor = Ui.Side; bar.BackColor = Ui.Head;
            footer.BackColor = Ui.Head; footer.ForeColor = Ui.Dim;
            searchBox.Theme();
            design.Icon = Ui.Dark ? Glyph.Sun : Glyph.Moon;
            video.Redraw();
            Ui.Caption(this);
            Invalidate(true);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            player = new Player(video.Handle);
            StartRemote();
            player.SetAudio(Store.Volume, false);
            tick.Start();
            all = Store.LoadList();
            Renumber();
            SetTab(all.Any(c => c.Favorite) ? 0 : 1);
            ActiveControl = list;
            if (all.Count == 0)
            {
                video.Show("Willkommen bei KabelTV", "Es sind noch keine Sender eingetragen.\nOben rechts auf „Einstellungen“ klicken.");
                if (MessageBox.Show(this, "Es sind noch keine Sender eingetragen.\n\nSenderliste jetzt von der FRITZ!Box laden?", "KabelTV",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) FirstLoad();
                return;
            }
            StartLast();
        }

        void StartLast()
        {
            var c = all.FirstOrDefault(x => x.Url == Store.LastUrl) ?? all.FirstOrDefault(x => x.Favorite) ?? all.FirstOrDefault();
            if (c != null) Select(c);
        }

        async void FirstLoad()
        {
            video.Show("Senderliste wird geladen …", "FRITZ!Box: " + Store.Host);
            try
            {
                var l = await Task.Run(() => FritzBox.Load(Store.Host));
                all = l;
                Renumber();
                Store.SaveList(all);
                SetTab(1);
                StartLast();
            }
            catch (Exception ex)
            {
                video.Show("Keine Senderliste gefunden", ex.Message + "\n\nIst auf der FRITZ!Box unter „DVB-C“ Live-TV aktiviert?\nAlternativ über „Einstellungen“ eine m3u-Datei öffnen.");
            }
        }

        void Renumber() { for (int i = 0; i < all.Count; i++) all[i].Number = i + 1; }

        void SetTab(int t)
        {
            tab = t;
            tabs.Selected = t;
            Fill();
            ActiveControl = list;
        }

        void Fill()
        {
            var q = search.Text.Trim();
            var sel = all.Where(c => q != "" ? c.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0
                : tab == 0 ? c.Favorite : c.Radio == (tab == 2)).ToArray();
            list.Items.Clear();
            list.Items.AddRange(sel);
            list.Changed();
            Mark();
        }

        void Mark()
        {
            list.Playing = current;
            var i = current == null ? -1 : list.Items.IndexOf(current);
            list.Reveal(i);
        }

        void ListClick(object s, MouseEventArgs e)
        {
            var i = list.IndexFromPoint(e.Location);
            if (i < 0 || i != pressed) return;
            var c = list.Items[i];
            if (list.OnStar(e.X) || e.Button == MouseButtons.Right)
            {
                c.Favorite = !c.Favorite;
                SaveList();
                if (tab == 0 && search.Text == "") Fill(); else list.Invalidate();
                return;
            }
            if (e.Button == MouseButtons.Left) Select(c);
        }

        void SaveList()
        {
            try { Store.SaveList(all); }
            catch (Exception ex) { MessageBox.Show(this, "Die Senderliste konnte nicht gespeichert werden:\n" + ex.Message, "KabelTV", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        void ShowNow()
        {
            now.Radio = current != null && current.Radio;
            now.Text = current == null ? "" : current.Number + "   " + current.Name + (text > 0 ? "   ·   Teletext " + text : "")
                + (!paused && behind > TimeSpan.Zero ? "   ·   " + Clock(behind) + " min hinter Live" : "");
        }

        void Labels()
        {
            var wide = Equals(pause.Tag, true);
            mute.Text = !wide ? "" : muted ? "Ton an" : "Ton aus";
            pause.Text = !wide ? "" : paused ? "Weiter" : "Pause";
            pause.Icon = paused ? Glyph.Play : Glyph.Pause;
            pause.Look = paused ? Look.Accent : Look.Normal;
            pause.Invalidate();
            // Visible waere im Vollbild immer false (Leiste ausgeblendet), daher eigener Merker
            var live = paused || behind > TimeSpan.Zero;
            if (live != liveShown) { liveShown = live; liveButton.Visible = live; }
        }

        static string Clock(TimeSpan t) { return (int)t.TotalMinutes + ":" + t.Seconds.ToString("00"); }
        TimeSpan Lag { get { return behind + (paused ? DateTime.UtcNow - pausedAt : TimeSpan.Zero); } }

        void TogglePause()
        {
            if (paused) { Resume(); return; }
            if (current == null || pending != null || player.State != 3) return;
            if (behind >= PauseLimit) { Note("Pause-Speicher voll – mit „Live“ zurück zum Livebild"); return; }
            if (Store.FreeBytes() < 5 * Gb) { Note("Zu wenig freier Speicherplatz für die Pause"); return; }
            paused = true;
            pausedAt = DateTime.UtcNow;
            player.Pause(true);
            Labels();
            ShowPause();
        }

        void Resume()
        {
            if (!paused) return;
            behind = Lag;
            paused = false;
            pauseSign.Off();
            player.Pause(false);
            Labels(); ShowNow();
        }

        void GoLive() { if (current != null && (paused || behind > TimeSpan.Zero)) Select(current); }

        void EndPause()
        {
            paused = false;
            behind = TimeSpan.Zero;
            pauseSign.Off();
            Labels();
        }

        void ShowPause()
        {
            if (WindowState == FormWindowState.Minimized) { pauseSign.Off(); return; }
            pauseSign.Pop(this, video.RectangleToScreen(video.ClientRectangle), current != null && current.Radio, Clock(Lag));
        }

        void Note(string t) { if (player.HasVideo) player.Osd(t, Math.Max(20, video.Height / 24)); else video.Show(current.Name, t); }

        // ---------------------------------------------------------- Fernbedienung

        readonly Remote remote = new Remote();
        readonly System.Windows.Forms.Timer repeat = new System.Windows.Forms.Timer();
        int held;              // Taste, die gerade gehalten wird
        int heldFav;           // 1-4: Taste mit Lieblingssender, lang = merken
        bool heldNav;          // Taste steuert Liste oder Teletext
        bool heldDone;         // langes Druecken schon ausgefuehrt
        EditForm settings;     // offene Einstellungen
        bool browse, standby;  // Senderliste per Fernbedienung offen / Fernsehen "aus"
        DateTime browseTouch, standbySince;
        Channel previous;

        void StartRemote()
        {
            repeat.Tick += (s, e) => Repeat();
            remote.Key += (k, down) => { if (!closing && IsHandleCreated) try { BeginInvoke((Action)(() => RemoteKey(k, down))); } catch (InvalidOperationException) { } };
            remote.Status += () => { if (!closing && IsHandleCreated) try { BeginInvoke((Action)RemoteStatus); } catch (InvalidOperationException) { } };
            remote.Start();
        }

        void RemoteStatus()
        {
            footer.Text = Footer + (!remote.Plugged ? "" : "  ·  Fernbedienung " + (!remote.Connected ? "bereit, Taste drücken zum Verbinden"
                : remote.Battery < 0 ? "verbunden" : remote.Battery <= 15 ? "Batterie fast leer (" + remote.Battery + " %)" : "Batterie " + remote.Battery + " %"));
            if (!remote.Connected) { repeat.Stop(); held = 0; }
        }

        void RemoteKey(int k, bool down)
        {
            k = RemoteKeys.Normal(k);
            if (settings != null) { repeat.Stop(); held = 0; if (down) settings.ShowKey(k); return; } // nur anzeigen, welche Taste es ist
            if (!CanFocus && WindowState != FormWindowState.Minimized) return; // anderes Fenster ist offen
            if (!down)
            {
                if (k == held)
                {
                    repeat.Stop(); held = 0;
                    if (heldFav > 0 && !heldDone && !standby) JumpTo(heldFav - 1);
                }
                return;
            }
            var act = RemoteKeys.Action(k);
            repeat.Stop(); held = k; heldDone = false; heldFav = 0; heldNav = false;
            if (act == "standby" || standby && k == RemoteKeys.Power) { Standby(!standby); return; }
            if (standby) return;
            heldNav = Steers(k);
            if (!heldNav && act.StartsWith("fav", StringComparison.Ordinal)) { heldFav = act[3] - '0'; repeat.Interval = 1300; repeat.Start(); return; }
            var again = heldNav ? k == RemoteKeys.Up || k == RemoteKeys.Down : act == "lauter" || act == "leiser";
            Press(k);
            if (again) { repeat.Interval = 450; repeat.Start(); }
        }

        void Repeat()
        {
            if (heldFav > 0)
            {
                repeat.Stop(); heldDone = true;
                if (current == null) return;
                Store.AppKeys[heldFav - 1] = current.Url;
                Store.SaveSettings();
                Note("Lieblingssender " + heldFav + " ist jetzt " + current.Name);
                return;
            }
            repeat.Interval = 130;
            if (held == 0 || standby || heldNav != Steers(held)) repeat.Stop(); // Liste inzwischen zu
            else Press(held);
        }

        // In Senderliste und Teletext haben Steuerkreuz, OK und Zurueck feste Aufgaben,
        // sonst gilt die eingestellte Belegung
        bool Steers(int k)
        {
            return (browse || text > 0) && (k == RemoteKeys.Up || k == RemoteKeys.Down || k == RemoteKeys.Left || k == RemoteKeys.Right || k == RemoteKeys.Ok || k == RemoteKeys.Back);
        }

        void Press(int k) { if (Steers(k)) Steer(k); else Do(RemoteKeys.Action(k)); }

        void Steer(int k)
        {
            switch (k)
            {
                case RemoteKeys.Up:
                case RemoteKeys.Down:
                    var d = k == RemoteKeys.Up ? -1 : 1;
                    if (text > 0) OpenText(d < 0 ? (text >= 899 ? 100 : text + 1) : (text <= 100 ? 899 : text - 1));
                    else MoveCursor(d);
                    break;
                case RemoteKeys.Left:
                case RemoteKeys.Right:
                    var r = k == RemoteKeys.Right ? 1 : -1;
                    if (text > 0) OpenText(Math.Max(100, Math.Min(899, text + 10 * r)));
                    else { SetTab((tab + r + 3) % 3); Browse(); }
                    break;
                case RemoteKeys.Ok: if (text == 0) Choose(); break;
                case RemoteKeys.Back: if (text > 0) CloseText(); else EndBrowse(); break;
            }
        }

        void Choose()
        {
            if (list.Pointed < 0 || list.Pointed >= list.Items.Count) return;
            var c = list.Items[list.Pointed];
            EndBrowse();
            if (c != current) Select(c);
        }

        void Do(string action)
        {
            switch (action)
            {
                case "hoch": EndBrowse(); Zap(-1); break;
                case "runter": EndBrowse(); Zap(1); break;
                case "letzter": EndBrowse(); if (previous != null && all.Contains(previous)) Select(previous); break;
                case "ok": if (browse) Choose(); else { if (text > 0) CloseText(); Browse(); } break;
                case "liste": if (browse) EndBrowse(); else { if (text > 0) CloseText(); Browse(); } break;
                case "vollbild":
                    EndBrowse();
                    if (text > 0) CloseText();
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    Activate();
                    if (!full) ToggleFull();
                    break;
                case "vollbildwechsel": EndBrowse(); ToggleFull(); break;
                case "text": EndBrowse(); ToggleText(); break;
                case "pause": TogglePause(); break;
                case "live": GoLive(); break;
                case "lauter": Vol(5); break;
                case "leiser": Vol(-5); break;
                case "stumm": ToggleMute(); break;
                case "info": Info(); break;
            }
        }

        // Senderliste mit Auswahlrahmen: hoch/runter waehlt, OK schaltet um, links/rechts wechselt die Gruppe
        void Browse()
        {
            browse = true;
            browseTouch = DateTime.UtcNow;
            if (search.Text != "") search.Text = "";
            if (!side.Visible) side.Visible = true;
            list.Pointed = Math.Max(0, current == null ? 0 : list.Items.IndexOf(current));
            list.Reveal(list.Pointed);
        }

        void MoveCursor(int d)
        {
            browseTouch = DateTime.UtcNow;
            if (list.Items.Count == 0) return;
            list.Pointed = (list.Pointed + d + list.Items.Count) % list.Items.Count;
            list.Reveal(list.Pointed);
        }

        void EndBrowse()
        {
            if (!browse) return;
            browse = false;
            list.Pointed = -1;
            if (full) { side.Visible = false; ActiveControl = null; Focus(); }
            Mark();
        }

        void Info()
        {
            if (current != null) player.Osd(current.Number + "  " + current.Name + "   " + DateTime.Now.ToString("HH:mm"), Math.Max(24, video.Height / 16));
        }

        // Lieblingssender 1-4: gemerkter Sender, sonst der erste bis vierte Favorit
        public static Channel Fav(List<Channel> l, int n) { return l.FirstOrDefault(x => x.Url == Store.AppKeys[n]) ?? l.Where(x => x.Favorite).Skip(n).FirstOrDefault(); }

        void JumpTo(int n)
        {
            var c = Fav(all, n);
            EndBrowse();
            if (c == null) Note("Lieblingssender " + (n + 1) + " ist frei – lange drücken merkt den Sender");
            else if (c != current || text > 0) Select(c);
            else Info();
        }

        // Power-Taste: Wiedergabe beenden (gibt den Empfaenger der FRITZ!Box frei), Programm bleibt bereit
        void Standby(bool on)
        {
            if (!on)
            {
                standby = false;
                if (Win.IsWindows) Win.mouse_event(1, 1, 0, 0, IntPtr.Zero); // Bildschirm aufwecken
                if (current != null) Select(current); else StartLast();
                return;
            }
            EndBrowse(); EndPause(); overlay.Off();
            standby = true;
            standbySince = DateTime.UtcNow;
            text = 0; ShowNow();
            tune.Stop(); pending = null;
            player.Stop();
            video.Playing = false; video.Radio = false; video.Cinema = true; video.Logo = null;
            video.Show("KabelTV ist aus", "Einschalten mit der Power-Taste oder einem Sender aus der Liste");
            if (Win.IsWindows) Win.SetThreadExecutionState(0x80000000);
        }

        void ToggleText()
        {
            if (text > 0) { CloseText(); return; }
            if (current == null || current.Radio || !player.HasVideo) return;
            OpenText(100);
        }

        void OpenText(int page)
        {
            text = page;
            digits = ""; digitTimer.Stop();
            ShowNow();
            player.ShowText(page);
            player.Osd("Text " + page, Math.Max(20, video.Height / 20));
        }

        void CloseText()
        {
            text = 0;
            digits = ""; digitTimer.Stop();
            ShowNow();
            player.HideText();
        }

        void Select(Channel c)
        {
            text = 0;
            standby = false;
            EndPause();
            if (current != null && current != c) previous = current;
            current = c;
            Store.LastUrl = c.Url;
            ShowNow();
            Text = c.Name + " – KabelTV";
            video.Playing = false;
            video.Cinema = !c.Radio;
            video.Radio = c.Radio;
            video.Show(c.Name, "Sender wird eingestellt …");
            video.Logo = null;
            if (c.Radio) LoadLogo(c);
            if (list.Items.IndexOf(c) < 0 && search.Text == "") SetTab(c.Radio ? 2 : 1); else Mark();
            retryAt = DateTime.MaxValue;
            player.Error = null;
            player.Started = DateTime.UtcNow;
            pending = c;
            osdDue = true;
            tune.Stop(); tune.Start();
            if (full) player.Osd(c.Number + "  " + c.Name, Math.Max(24, video.Height / 16));
        }
        bool osdDue;

        async void LoadLogo(Channel c)
        {
            await Task.Delay(200); // beim schnellen Durchschalten nichts laden
            if (current != c) return;
            var img = await Task.Run(() => Logos.Load(c.Name));
            if (current == c && !closing) video.Logo = img;
            else if (img != null) img.Dispose();
        }

        void ChooseLogo(Channel c)
        {
            using (var d = new OpenFileDialog { Title = "Logo für " + c.Name, Filter = "Bilder|*.png;*.jpg;*.jpeg;*.gif;*.bmp" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { Logos.Assign(c.Name, d.FileName); if (current == c) LoadLogo(c); }
                catch (Exception ex) { MessageBox.Show(this, "Das Bild konnte nicht übernommen werden:\n" + ex.Message, "KabelTV", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        void Zap(int dir)
        {
            if (list.Items.Count == 0) return;
            var i = current == null ? -1 : list.Items.IndexOf(current);
            var n = i < 0 ? 0 : (i + dir + list.Items.Count) % list.Items.Count;
            Select(list.Items[n]);
        }

        void Vol(int d)
        {
            Store.Volume = Math.Max(0, Math.Min(100, Store.Volume + d));
            muted = false;
            AudioChanged();
        }

        void ToggleMute() { muted = !muted; AudioChanged(); }

        void AudioChanged()
        {
            Labels();
            mute.Icon = muted ? Glyph.Muted : Glyph.Sound;
            mute.Alert = muted;
            mute.Invalidate();
            player.SetAudio(Store.Volume, muted);
            volume.Set(Store.Volume, muted);
            if (full) overlay.Pop(this, video.RectangleToScreen(video.ClientRectangle), Store.Volume, muted);
        }

        void ToggleFull()
        {
            full = !full;
            SuspendLayout();
            if (full)
            {
                oldState = WindowState;
                oldBounds = oldState == FormWindowState.Normal ? Bounds : RestoreBounds;
                WindowState = FormWindowState.Normal; // sonst bleibt die Taskleiste sichtbar
                FormBorderStyle = FormBorderStyle.None;
                Bounds = Screen.FromRectangle(oldBounds).Bounds;
            }
            else
            {
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = oldBounds;
                WindowState = oldState;
            }
            head.Visible = side.Visible = bar.Visible = footer.Visible = !full;
            ResumeLayout();
            lastMove = DateTime.UtcNow;
            overlay.Off();
            if (!full) HideCursor(false);
            else player.Osd("Zurück mit Esc · Senderliste: Maus an den linken Rand", Math.Max(20, video.Height / 26));
            Mark();
            Focus();
            if (side.Visible) ActiveControl = list;
        }

        void HideCursor(bool hide)
        {
            if (hide == cursorHidden) return;
            cursorHidden = hide;
            if (hide) Cursor.Hide(); else Cursor.Show();
        }

        void Tick()
        {
            if (closing || player == null) return;
            var mouse = Cursor.Position;
            if (mouse != lastMouse) { lastMouse = mouse; lastMove = DateTime.UtcNow; }
            if (full)
            {
                var p = PointToClient(mouse);
                bool active = ActiveForm == this || ActiveForm == overlay || ActiveForm == pauseSign;
                if (active && !side.Visible && p.X <= Ui.S(6) && p.X >= 0) { side.Visible = true; Mark(); }
                else if (side.Visible && !browse && p.X > side.Width + Ui.S(20)) { side.Visible = false; ActiveControl = null; Focus(); }
                HideCursor(active && !side.Visible && (DateTime.UtcNow - lastMove).TotalSeconds > 3);
            }
            if (browse && (DateTime.UtcNow - browseTouch).TotalSeconds > 12) EndBrowse();
            if (standby) { if ((DateTime.UtcNow - standbySince).TotalSeconds < 5) video.Invalidate(); return; } // letztes Bild ueberdecken
            if (player.Error != null) { video.Show("Fehler", player.Error); return; }
            if (current == null || pending != null) return;

            var age = (DateTime.UtcNow - player.Started).TotalSeconds;
            var st = player.State;
            video.Playing = st == 3 && current.Radio && !muted;
            if (text > 0 && player.TextState == 2)
            {
                text = 0; ShowNow();
                player.Osd("Kein Teletext auf diesem Sender", Math.Max(20, video.Height / 20));
            }
            if (paused)
            {
                if (player.PauseFailed) { EndPause(); Note("Pause ist bei diesem Sender nicht möglich"); }
                else if (Lag >= PauseLimit || Store.FreeBytes() < 2 * Gb) Resume(); // Grenze erreicht: weiterspielen
                else if (st == 4 || st == 3)
                {
                    ShowPause();
                    if (Win.IsWindows) Win.SetThreadExecutionState(0x80000001); // PC wach halten, Bildschirm darf aus
                    return;
                }
                else EndPause(); // Verbindung verloren
            }
            if (st == 3)
            {
                retryAt = DateTime.MaxValue;
                // Bildschirmschoner und Standby waehrend der Wiedergabe verhindern
                if (Win.IsWindows) Win.SetThreadExecutionState(0x80000003);
                if (player.HasVideo && osdDue)
                {
                    osdDue = false;
                    player.Osd(current.Number + "  " + current.Name, Math.Max(24, video.Height / 16));
                }
                if (current.Radio) video.Show(current.Name, "Radio");
                else if (!player.HasVideo && age > 12 + Store.Buffer / 1000) NoPicture();
                return;
            }
            if (Win.IsWindows) Win.SetThreadExecutionState(0x80000000);
            if ((st == 6 || st == 7 || st == 5) && age > 1.5)
            {
                if (retryAt == DateTime.MaxValue) { retryAt = DateTime.UtcNow.AddSeconds(4); NoPicture(); }
                else if (DateTime.UtcNow > retryAt) { retryAt = DateTime.MaxValue; osdDue = true; text = 0; EndPause(); ShowNow(); player.Play(current); }
            }
            else if (age > 12 + Store.Buffer / 1000) NoPicture();
        }

        void NoPicture()
        {
            video.Show(current.Name, "Im Moment kein Empfang – es wird weiter versucht.\n\nMögliche Gründe: FRITZ!Box nicht erreichbar, alle TV-Empfänger der Box belegt,\nSender verschlüsselt oder von der Windows-Firewall blockiert.");
        }

        void ShowTracks(Point at)
        {
            player.Tracks((audio, subs) => { if (!closing) BeginInvoke((Action)(() => TrackMenu(at, audio, subs))); });
        }

        void TrackMenu(Point at, List<Track> audio, List<Track> subs)
        {
            var m = new ContextMenuStrip { Font = Ui.F(17), Renderer = new ToolStripProfessionalRenderer(new MenuColors()), ForeColor = Ui.Text, BackColor = Ui.Card };
            Section(m, "Tonspur", audio.Where(t => t.Id >= 0).ToList(), player.SetAudioTrack);
            Section(m, "Untertitel", subs, id => { text = 0; ShowNow(); player.SetSubtitle(id); });
            m.Items.Add(new ToolStripSeparator());
            var ch = current;
            if (ch != null && ch.Radio && Logos.FileName(ch.Name) != "") m.Items.Add("Eigenes Logo wählen …", null, (s, e) => ChooseLogo(ch));
            m.Items.Add(full ? "Vollbild beenden" : "Vollbild", null, (s, e) => ToggleFull());
            m.Show(at);
        }

        static void Section(ContextMenuStrip m, string title, List<Track> tracks, Action<int> pick)
        {
            m.Items.Add(new ToolStripMenuItem(title) { Enabled = false });
            if (tracks.Count == 0) m.Items.Add(new ToolStripMenuItem("   keine Auswahl") { Enabled = false });
            foreach (var t in tracks)
            {
                var id = t.Id;
                m.Items.Add(new ToolStripMenuItem(t.Name.Replace("&", "&&"), null, (s, e) => pick(id)) { Checked = t.Active });
            }
        }

        void Manage()
        {
            var oldBuffer = Store.Buffer;
            using (var d = new EditForm(all))
            {
                d.Icon = Icon;
                settings = d;
                try { if (d.ShowDialog(this) != DialogResult.OK) return; }
                finally { settings = null; }
                all = d.Result;
            }
            Renumber();
            SaveList();
            Store.SaveSettings();
            var url = current != null ? current.Url : "";
            var same = all.FirstOrDefault(c => c.Url == url);
            if (same != null) { current = same; ShowNow(); }
            SetTab(tab == 0 && !all.Any(c => c.Favorite) ? 1 : tab);
            if (same == null) { current = null; StartLast(); }
            else if (Store.Buffer != oldBuffer) Select(same); // neuen Puffer sofort anwenden
        }

        void Digit(int d)
        {
            if (text > 0)
            {
                // Im Teletext waehlen drei Ziffern (100-899) eine Textseite
                if (digits == "" && (d == 0 || d == 9)) return;
                digits += d;
                if (digits.Length == 3) { OpenText(int.Parse(digits)); return; }
                now.Text = "Teletext " + digits.PadRight(3, '_');
                player.Osd("Text " + digits.PadRight(3, '-'), Math.Max(20, video.Height / 20));
                digitTimer.Stop(); digitTimer.Start();
                return;
            }
            if (digits.Length >= 4) digits = "";
            digits += d;
            now.Text = digits + " _";
            player.Osd(digits, Math.Max(24, video.Height / 12));
            digitTimer.Stop(); digitTimer.Start();
        }

        void GoNumber()
        {
            digitTimer.Stop();
            if (text > 0) { digits = ""; ShowNow(); return; }
            int n;
            var ok = int.TryParse(digits, out n);
            digits = "";
            var c = ok ? all.FirstOrDefault(x => x.Number == n) : null;
            if (c != null) Select(c);
            else ShowNow();
        }

        public bool HandleKey(ref Message msg, Keys k) { return ProcessCmdKey(ref msg, k); }

        protected override bool ProcessCmdKey(ref Message msg, Keys k)
        {
            if (player == null) return base.ProcessCmdKey(ref msg, k);
            if (search.Focused)
            {
                if (k == Keys.Escape) { search.Text = ""; ActiveControl = list; return true; }
                if (k == Keys.Enter) { if (list.Items.Count > 0) Select(list.Items[0]); ActiveControl = list; return true; }
                if (k != Keys.Up && k != Keys.Down && k != Keys.F11) return base.ProcessCmdKey(ref msg, k);
                ActiveControl = list;
            }
            if (text > 0)
                switch (k)
                {
                    case Keys.Up: OpenText(text >= 899 ? 100 : text + 1); return true;
                    case Keys.Down: OpenText(text <= 100 ? 899 : text - 1); return true;
                    case Keys.Escape: CloseText(); return true;
                }
            switch (k)
            {
                case Keys.T: ToggleText(); return true;
                case Keys.Space: case Keys.MediaPlayPause: TogglePause(); return true;
                case Keys.L: GoLive(); return true;
                case Keys.Up: case Keys.PageUp: case Keys.MediaPreviousTrack: Zap(-1); return true;
                case Keys.Down: case Keys.PageDown: case Keys.MediaNextTrack: Zap(1); return true;
                case Keys.Left: case Keys.Subtract: case Keys.OemMinus: Vol(-5); return true;
                case Keys.Right: case Keys.Add: case Keys.Oemplus: Vol(5); return true;
                case Keys.M: ToggleMute(); return true;
                case Keys.F: case Keys.F11: ToggleFull(); return true;
                case Keys.Escape: if (full) ToggleFull(); return true;
                case Keys.Enter: if (digits != "") GoNumber(); else ToggleFull(); return true;
                case Keys.Control | Keys.F: if (!full) ActiveControl = search; return true;
            }
            if (k >= Keys.D0 && k <= Keys.D9) { Digit(k - Keys.D0); return true; }
            if (k >= Keys.NumPad0 && k <= Keys.NumPad9) { Digit(k - Keys.NumPad0); return true; }
            return base.ProcessCmdKey(ref msg, k);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            var p = PointToClient(Cursor.Position);
            if (player != null && (!side.Visible || p.X > side.Width)) Vol(e.Delta > 0 ? 5 : -5);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (player == null || player.Finished) { Store.SaveSettings(); return; }
            // Stream sauber beenden, damit die FRITZ!Box den Tuner sofort freigibt
            e.Cancel = true;
            if (closing) return;
            closing = true;
            overlay.Off(); pauseSign.Off();
            Store.SaveSettings();
            Hide();
            tick.Stop(); tune.Stop();
            remote.Stop();
            player.Shutdown();
            var until = DateTime.UtcNow.AddSeconds(4);
            var t = new System.Windows.Forms.Timer { Interval = 50 };
            t.Tick += (s, a) => { if (player.Finished || DateTime.UtcNow > until) { t.Stop(); Environment.Exit(0); } };
            t.Start();
        }
    }

    // Zeichnung der Fernbedienung in der Mitte, links und rechts die Belegung mit Linien zur
    // jeweiligen Taste. Koordinaten beziehen sich auf das Originalbild.
    class RemoteView : Drawn
    {
        class Spot
        {
            public int Code; public bool Right; public PointF Dot; public PointF[] Way; public RectangleF[] Keys;
        }
        const float OffX = 311, OffY = 163, ImgW = 241, ImgH = 842;
        static readonly Bitmap Picture = LoadPicture();
        static Bitmap LoadPicture()
        {
            try { using (var i = typeof(RemoteView).Assembly.GetManifestResourceStream("fernbedienung.png")) using (var t = Image.FromStream(i)) return new Bitmap(t); }
            catch (Exception) { return null; }
        }
        static RectangleF Rc(float cx, float cy, float w, float h) { return new RectangleF(cx - w / 2, cy - h / 2, w, h); }
        static Spot P(int code, bool right, float x, float y, RectangleF key, params PointF[] way)
        {
            return new Spot { Code = code, Right = right, Dot = new PointF(x, y), Keys = new[] { key }, Way = way };
        }

        // Je Seite von oben nach unten, damit sich keine Linien kreuzen
        static readonly Spot[] Spots =
        {
            P(RemoteKeys.Power, false, 346, 220, Rc(363, 220, 38, 38)),
            P(RemoteKeys.Up, false, 431, 336, Rc(431, 336, 90, 34)),
            P(RemoteKeys.Left, false, 358, 410, Rc(358, 410, 34, 90)),
            P(0x20223, false, 414, 528, Rc(431, 545, 50, 50), new PointF(397, 511)),
            P(RemoteKeys.Back, false, 341, 545, Rc(364, 545, 50, 50)),
            P(0x200CD, false, 414, 595, Rc(431, 612, 50, 50), new PointF(397, 578)),
            P(0x200B4, false, 341, 612, Rc(364, 612, 50, 50)),
            P(0x200E2, false, 341, 679, Rc(364, 679, 50, 50)),
            P(0x200EA, false, 409, 743, Rc(431, 741, 48, 54)),
            P(0xEF00A1, false, 342, 804, Rc(381, 804, 82, 31)),
            P(0xEF00A3, false, 342, 854, Rc(381, 854, 82, 31)),
            P(0x20221, true, 455, 273, Rc(431, 273, 50, 50)),
            P(RemoteKeys.Ok, true, 470, 380, Rc(431, 410, 106, 106)),
            P(RemoteKeys.Right, true, 505, 420, Rc(505, 410, 34, 90)),
            P(RemoteKeys.Down, true, 440, 485, Rc(431, 484, 90, 34), new PointF(464, 509)),
            P(0x20040, true, 521, 545, Rc(498, 545, 50, 50)),
            P(0x200B3, true, 521, 612, Rc(498, 612, 50, 50)),
            P(0x200E9, true, 450, 660, Rc(431, 681, 48, 54), new PointF(465, 645)),
            P(0x2008D, true, 521, 679, Rc(498, 679, 50, 50)),
            P(0xEF00A2, true, 520, 804, Rc(480, 804, 82, 31)),
            P(0xEF00A4, true, 520, 854, Rc(480, 854, 82, 31))
        };

        class Card { public int Code; public Spot Spot; public string Name, Text; public bool Free; public RectangleF Box; }
        readonly List<Card> cards = new List<Card>();
        int hot = -1, selected = -1;
        int mainRows, moreRows;
        RectangleF image;
        public event Action<int, Rectangle> Picked;

        public RemoteView() { SetStyle(ControlStyles.Selectable, false); }

        public int MinHeight { get { return Ui.S(42) * (mainRows + moreRows) + Ui.S(12); } }
        public int Selected { get { return selected; } set { selected = value; Invalidate(); } }
        public Rectangle BoxOf(int code) { var c = cards.FirstOrDefault(x => x.Code == code); return c == null ? Rectangle.Empty : Rectangle.Round(c.Box); }

        // text liefert die Beschriftung, "" steht fuer eine freie Taste; more = Tasten anderer Modelle
        public void Fill(Dictionary<int, string> map, Func<string, string> text)
        {
            cards.Clear();
            foreach (var s in Spots) cards.Add(new Card { Code = s.Code, Spot = s });
            foreach (var k in map.Keys.Where(k => Spots.All(s => s.Code != k)).OrderBy(k => k)) cards.Add(new Card { Code = k });
            foreach (var c in cards) { c.Name = RemoteKeys.Name(c.Code); c.Text = text(map[c.Code]); c.Free = map[c.Code] == ""; }
            mainRows = Math.Max(Spots.Count(s => s.Right), Spots.Count(s => !s.Right));
            moreRows = (cards.Count - Spots.Length + 1) / 2;
            Arrange();
        }

        void Arrange()
        {
            if (Width < 10 || cards.Count == 0) return;
            float pitch = Math.Min(Ui.S(52), (Height - Ui.S(12)) / (float)(mainRows + moreRows)), h = pitch - Ui.S(5), top = Ui.S(6), area = pitch * mainRows;
            float ih = Math.Min(area - Ui.S(4), Ui.S(620)), iw = ih * ImgW / ImgH, gap = Ui.S(34);
            image = new RectangleF((Width - iw) / 2, top + (area - ih) / 2, iw, ih);
            float w = image.X - gap - Ui.S(10), right = image.Right + gap;
            foreach (var side in new[] { false, true })
            {
                var l = cards.Where(c => c.Spot != null && c.Spot.Right == side).ToList();
                var step = area / l.Count;
                for (int i = 0; i < l.Count; i++) l[i].Box = new RectangleF(side ? right : Ui.S(10), top + step * i + (step - h) / 2, w, h);
            }
            var more = cards.Where(c => c.Spot == null).ToList();
            for (int i = 0; i < more.Count; i++) more[i].Box = new RectangleF(i % 2 == 1 ? right : Ui.S(10), top + area + pitch * (i / 2) + Ui.S(2), w, h);
            Invalidate();
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Arrange(); }

        PointF Map(PointF p) { var f = image.Width / ImgW; return new PointF(image.X + (p.X - OffX) * f, image.Y + (p.Y - OffY) * f); }
        RectangleF Map(RectangleF r) { var f = image.Width / ImgW; var p = Map(r.Location); return new RectangleF(p.X, p.Y, r.Width * f, r.Height * f); }

        // Feld oder Taste unter der Maus. OK liegt im Steuerkreuz und wird daher rund geprueft
        int Hit(Point p)
        {
            foreach (var c in cards)
            {
                if (c.Box.Contains(p)) return c.Code;
                if (c.Spot == null) continue;
                foreach (var k in c.Spot.Keys)
                {
                    var r = Map(k);
                    if (!r.Contains(p)) continue;
                    if (c.Code != RemoteKeys.Ok) return c.Code;
                    double dx = p.X - r.X - r.Width / 2, dy = p.Y - r.Y - r.Height / 2;
                    if (dx * dx + dy * dy < r.Width * r.Width / 4) return c.Code;
                }
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var h = Hit(e.Location);
            if (h == hot) return;
            hot = h;
            Cursor = h < 0 ? Cursors.Default : Cursors.Hand;
            Invalidate();
        }
        protected override void OnMouseLeave(EventArgs e) { hot = -1; base.OnMouseLeave(e); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            var h = Hit(e.Location);
            if (h < 0 || e.Button != MouseButtons.Left) return;
            Selected = h;
            if (Picked != null) Picked(h, BoxOf(h));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (Picture != null)
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(Picture, image);
                g.PixelOffsetMode = PixelOffsetMode.Default;
            }
            foreach (var c in cards.OrderBy(x => x.Code == hot || x.Code == selected))
            {
                bool mark = c.Code == selected, on = mark || c.Code == hot;
                if (c.Spot != null)
                {
                    if (on)
                        foreach (var k in c.Spot.Keys)
                            using (var q = Ui.Round(Map(k), k.Width))
                            using (var b = new SolidBrush(Color.FromArgb(mark ? 110 : 60, Ui.AccentB))) g.FillPath(b, q);
                    float edge = c.Spot.Right ? image.Right + Ui.S(5) : image.X - Ui.S(5), end = c.Spot.Right ? c.Box.X : c.Box.Right;
                    var pts = new List<PointF> { Map(c.Spot.Dot) };
                    pts.AddRange(c.Spot.Way.Select(Map));
                    pts.Add(new PointF(edge, pts[pts.Count - 1].Y));
                    pts.Add(new PointF(end, c.Box.Y + c.Box.Height / 2));
                    using (var pen = new Pen(on ? Ui.AccentB : Color.FromArgb(150, 0x7a, 0x86, 0x9a), (on ? 2f : 1.2f) * Ui.Scale) { LineJoin = LineJoin.Round }) g.DrawLines(pen, pts.ToArray());
                    float d = Ui.S(on ? 7 : 5);
                    using (var b = new SolidBrush(on ? Ui.AccentB : Color.FromArgb(0x7a, 0x86, 0x9a))) g.FillEllipse(b, pts[0].X - d / 2, pts[0].Y - d / 2, d, d);
                }
                Ui.Box(g, c.Box, Ui.S(8), on ? Ui.Hover : Ui.Card, on ? Ui.Hover : Ui.Card, on ? Ui.AccentB : Ui.Border);
                var r = Rectangle.Round(c.Box);
                var half = r.Height / 2;
                var flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
                using (var small = Ui.F(12))
                using (var big = Ui.F(15))
                {
                    TextRenderer.DrawText(g, c.Name, small, new Rectangle(r.X + Ui.S(12), r.Y + Ui.S(2), r.Width - Ui.S(20), half - Ui.S(2)), Ui.Dim, flags | TextFormatFlags.VerticalCenter);
                    TextRenderer.DrawText(g, c.Text, big, new Rectangle(r.X + Ui.S(12), r.Y + half - Ui.S(3), r.Width - Ui.S(20), half + Ui.S(1)), c.Free ? Ui.Dim : Ui.Text, flags | TextFormatFlags.VerticalCenter);
                }
            }
        }
    }

    // -------------------------------------------------------- Einstellungen

    class EditForm : Form
    {
        public List<Channel> Result;
        readonly DataGridView grid;
        readonly RemoteView keys;
        readonly Panel channelPage, keyPage;
        readonly Segments tabs;
        readonly Dictionary<int, string> map = new Dictionary<int, string>(RemoteKeys.Map);
        readonly TextBox host;
        readonly Label info;
        readonly PillButton box;
        readonly ComboBox buffer;
        readonly List<int> bufferValues = new List<int> { 1000, 2000, 3000, 5000, 8000 };

        static DataGridView Grid()
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Ui.Side, BorderStyle = BorderStyle.None, GridColor = Ui.Back, EnableHeadersVisualStyles = false,
                ColumnHeadersHeight = Ui.S(34), ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing
            };
            g.DefaultCellStyle.Font = g.ColumnHeadersDefaultCellStyle.Font = Ui.F(15);
            g.DefaultCellStyle.BackColor = Ui.Side;
            g.DefaultCellStyle.ForeColor = Ui.Text;
            g.DefaultCellStyle.SelectionBackColor = Ui.Hover;
            g.DefaultCellStyle.SelectionForeColor = Ui.Text;
            g.ColumnHeadersDefaultCellStyle.BackColor = Ui.Head;
            g.ColumnHeadersDefaultCellStyle.ForeColor = Ui.Text;
            g.RowTemplate.Height = Ui.S(32);
            return g;
        }

        public EditForm(List<Channel> channels)
        {
            Text = "Einstellungen";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(Ui.S(980), Ui.S(620));
            MinimumSize = new Size(Ui.S(960), Ui.S(420));
            MinimizeBox = false;
            ShowInTaskbar = false;
            BackColor = Ui.Back;
            ForeColor = Ui.Text;
            Font = Ui.F(15);

            var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = Ui.S(56), Padding = new Padding(Ui.S(6), Ui.S(2), 0, 0), WrapContents = false };
            top.Controls.Add(new Label { Text = "FRITZ!Box:", AutoSize = true, Margin = new Padding(Ui.S(4), Ui.S(15), 0, 0) });
            host = new TextBox { BackColor = Ui.Card, ForeColor = Ui.Text, BorderStyle = BorderStyle.FixedSingle, Text = Store.Host, Width = Ui.S(150), Margin = new Padding(Ui.S(4), Ui.S(12), Ui.S(4), 0) };
            top.Controls.Add(host);
            box = Ui.Btn("Sender von der Box laden", 220, (s, e) => FromBox());
            top.Controls.Add(box);
            top.Controls.Add(Ui.Btn("m3u-Datei öffnen …", 180, (s, e) => FromFile()));
            top.Controls.Add(Ui.Btn("Liste exportieren …", 180, (s, e) => Export()));

            grid = Grid();
            grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Nr.", ReadOnly = true, FillWeight = 7 });
            grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Favorit", FillWeight = 9 });
            grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Radio", FillWeight = 8 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Name", FillWeight = 32 });
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Link", FillWeight = 60 });
            foreach (DataGridViewColumn c in grid.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
            grid.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0 && e.ColumnIndex >= 3) grid.BeginEdit(true); };
            grid.RowsRemoved += (s, e) => Numbers();

            keys = new RemoteView { Location = Point.Empty };
            keys.Picked += Pick;

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = Ui.S(56) };
            var left = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(Ui.S(6), Ui.S(2), 0, 0) };
            left.Controls.Add(Ui.Btn("Hoch", 86, (s, e) => MoveRows(-1), Glyph.Up));
            left.Controls.Add(Ui.Btn("Runter", 96, (s, e) => MoveRows(1), Glyph.Down));
            left.Controls.Add(Ui.Btn("Neuer Sender", 144, (s, e) => AddRow(), Glyph.Plus));
            left.Controls.Add(Ui.Btn("Löschen", 90, (s, e) => DeleteRows()));
            left.Controls.Add(new Label { Text = "Puffer:", AutoSize = true, Margin = new Padding(Ui.S(16), Ui.S(15), 0, 0) });
            buffer = new ComboBox { BackColor = Ui.Card, ForeColor = Ui.Text, FlatStyle = FlatStyle.Flat, DropDownStyle = ComboBoxStyle.DropDownList, Width = Ui.S(80), Margin = new Padding(Ui.S(4), Ui.S(11), 0, 0) };
            if (!bufferValues.Contains(Store.Buffer)) { bufferValues.Add(Store.Buffer); bufferValues.Sort(); }
            foreach (var v in bufferValues) buffer.Items.Add((v / 1000.0).ToString("0.#") + " s");
            buffer.SelectedIndex = bufferValues.IndexOf(Store.Buffer);
            left.Controls.Add(buffer);
            new ToolTip().SetToolTip(buffer, "Größer = weniger Ruckler, aber längere Wartezeit beim Umschalten");
            var right = new FlowLayoutPanel { Dock = DockStyle.Right, Width = Ui.S(250), WrapContents = false, Padding = new Padding(0, Ui.S(2), 0, 0) };
            right.Controls.Add(Ui.Btn("Abbrechen", 110, (s, e) => DialogResult = DialogResult.Cancel));
            var ok = Ui.Btn("Speichern", 116, (s, e) => Ok(), Glyph.None, Look.Accent);
            right.Controls.Add(ok);
            var keyLeft = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Visible = false, Padding = new Padding(Ui.S(6), Ui.S(2), 0, 0) };
            keyLeft.Controls.Add(Ui.Btn("Standard wiederherstellen", 220, (s, e) => ResetKeys()));
            bottom.Controls.Add(left); bottom.Controls.Add(keyLeft); bottom.Controls.Add(right);
            info = new Label { Dock = DockStyle.Bottom, Height = Ui.S(30), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(Ui.S(10), 0, 0, 0), ForeColor = Ui.Dim, UseMnemonic = false };

            tabs = new Segments("Sender", "Fernbedienung") { Bounds = new Rectangle(Ui.S(10), Ui.S(9), Ui.S(320), Ui.S(38)) };
            var head = new Panel { Dock = DockStyle.Top, Height = Ui.S(54) };
            head.Controls.Add(tabs);
            channelPage = new Panel { Dock = DockStyle.Fill };
            channelPage.Controls.Add(grid); channelPage.Controls.Add(top);
            keyPage = new Panel { Dock = DockStyle.Fill, Visible = false, AutoScroll = true, BackColor = Ui.Side };
            keyPage.Controls.Add(keys);
            keyPage.Resize += (s, e) => FitKeys();
            tabs.Picked += i =>
            {
                grid.EndEdit();
                tabs.Selected = i;
                channelPage.Visible = left.Visible = i == 0;
                keyPage.Visible = keyLeft.Visible = i == 1;
                if (i == 1) ListKeys(-1);
                Info(i == 0 ? ChannelHint : KeyHint);
            };
            Controls.Add(channelPage); Controls.Add(keyPage); Controls.Add(info); Controls.Add(bottom); Controls.Add(head);
            HandleCreated += (s, e) => Ui.Caption(this);
            Put(channels);
            Info(ChannelHint);
        }

        const string ChannelHint = "Doppelklick auf Name oder Link zum Ändern. Mehrere Zeilen mit Strg oder Umschalt markieren.";
        const string KeyHint = "Taste oder Feld anklicken und Funktion wählen. Drücken auf der echten Fernbedienung zeigt die Taste hier an.";

        void ListKeys(int select)
        {
            var l = Take();
            keys.Fill(map, a => FunctionText(a, l));
            FitKeys();
            keys.Selected = select;
            var box = keys.BoxOf(select);
            if (select != -1 && (box.Bottom + keys.Top > keyPage.ClientSize.Height || box.Top + keys.Top < 0)) keyPage.AutoScrollPosition = new Point(0, box.Top - Ui.S(20));
        }

        // Nur wenn der Platz nicht reicht (kleines Fenster, viele fremde Tasten), wird gescrollt
        void FitKeys()
        {
            var h = Math.Max(keyPage.Height, keys.MinHeight);
            keys.Size = new Size(keyPage.Width - (h > keyPage.Height ? SystemInformation.VerticalScrollBarWidth : 0), h);
        }

        // Bei Lieblingssendern auch zeigen, welcher Sender gerade dahinter steckt
        static string FunctionText(string action, List<Channel> l)
        {
            if (!action.StartsWith("fav", StringComparison.Ordinal)) return RemoteKeys.Label(action);
            var c = MainForm.Fav(l, action[3] - '1');
            return RemoteKeys.Label(action) + (c == null ? "  (noch frei)" : "  (" + c.Name + ")");
        }

        void Pick(int code, Rectangle box)
        {
            var l = Take();
            var m = new ContextMenuStrip { Font = Ui.F(15), Renderer = new ToolStripProfessionalRenderer(new MenuColors()), ForeColor = Ui.Text, BackColor = Ui.Card };
            foreach (var a in RemoteKeys.Actions)
            {
                if (a == null) { m.Items.Add(new ToolStripSeparator()); continue; }
                var id = a[0];
                m.Items.Add(new ToolStripMenuItem(FunctionText(id, l).Replace("&", "&&"), null, (s, e) => { map[code] = id; ListKeys(code); }) { Checked = map[code] == id });
            }
            m.Show(keys, new Point(box.X, box.Bottom));
        }

        void ResetKeys()
        {
            map.Clear();
            foreach (var d in RemoteKeys.Defaults()) map[d.Key] = d.Value;
            ListKeys(-1);
            Info("Alle Tasten stehen wieder auf Standard. Zum Übernehmen „Speichern“ klicken.");
        }

        // Taste auf der Fernbedienung gedrueckt, waehrend die Einstellungen offen sind
        public void ShowKey(int code)
        {
            if (!keyPage.Visible) return;
            var fresh = !map.ContainsKey(code);
            if (fresh) map[code] = "";
            ListKeys(code);
            Info(fresh ? "Neue Taste gefunden. Feld anklicken und Funktion wählen." : "Gedrückt: " + RemoteKeys.Name(code));
        }

        void Info(string t) { info.Text = t; }

        void Put(IEnumerable<Channel> l)
        {
            grid.Rows.Clear();
            foreach (var c in l) grid.Rows[grid.Rows.Add(0, c.Favorite, c.Radio, c.Name, c.Url)].Tag = c.Clone();
            Numbers();
        }

        void Numbers() { for (int i = 0; i < grid.Rows.Count; i++) grid.Rows[i].Cells[0].Value = i + 1; }

        List<Channel> Take()
        {
            grid.EndEdit();
            var l = new List<Channel>();
            foreach (DataGridViewRow r in grid.Rows)
            {
                var c = ((Channel)r.Tag).Clone();
                c.Favorite = Equals(r.Cells[1].Value, true);
                c.Radio = Equals(r.Cells[2].Value, true);
                c.Name = Convert.ToString(r.Cells[3].Value).Trim();
                c.Url = Convert.ToString(r.Cells[4].Value).Trim();
                l.Add(c);
            }
            return l;
        }

        void Add(List<Channel> incoming)
        {
            var l = Take();
            int added, updated;
            M3u.Merge(l, incoming, out added, out updated);
            Put(l);
            Info(string.Format("{0} Sender gelesen: {1} neu, {2} Links aktualisiert. Zum Übernehmen „Speichern“ klicken.", incoming.Count, added, updated));
        }

        async void FromBox()
        {
            var h = host.Text.Trim();
            if (h == "") return;
            box.Enabled = false;
            Info("Senderliste wird von " + h + " geladen …");
            try
            {
                var l = await Task.Run(() => FritzBox.Load(h));
                if (IsDisposed) return;
                Store.Host = h;
                Add(l);
            }
            catch (Exception ex)
            {
                if (IsDisposed) return;
                Info("Laden fehlgeschlagen.");
                MessageBox.Show(this, ex.Message + "\n\nIst Live-TV auf der Box unter „DVB-C“ aktiviert? Sonst die m3u-Datei auf der Box herunterladen und hier öffnen.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            box.Enabled = true;
        }

        void FromFile()
        {
            using (var d = new OpenFileDialog { Filter = "Senderlisten (*.m3u;*.m3u8)|*.m3u;*.m3u8|Alle Dateien|*.*", Multiselect = true })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    var l = new List<Channel>();
                    foreach (var f in d.FileNames)
                        l.AddRange(M3u.Parse(M3u.Decode(File.ReadAllBytes(f)), Path.GetFileName(f).ToLowerInvariant().Contains("radio")));
                    if (l.Count == 0) Info("In der Datei wurden keine Sender gefunden."); else Add(l);
                }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        void Export()
        {
            using (var d = new SaveFileDialog { Filter = "Senderliste (*.m3u)|*.m3u", FileName = "sender.m3u" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(d.FileName, M3u.Write(Take()), new UTF8Encoding(false)); Info("Gespeichert: " + d.FileName); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            }
        }

        void AddRow()
        {
            grid.EndEdit();
            var i = grid.Rows.Add(0, true, false, "Neuer Sender", "");
            grid.Rows[i].Tag = new Channel();
            Numbers();
            grid.ClearSelection();
            grid.CurrentCell = grid.Rows[i].Cells[3];
            grid.BeginEdit(true);
        }

        void DeleteRows()
        {
            grid.EndEdit();
            foreach (var r in grid.SelectedRows.Cast<DataGridViewRow>().ToList()) grid.Rows.Remove(r);
        }

        void MoveRows(int dir)
        {
            grid.EndEdit();
            var idx = grid.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Index).OrderBy(i => i).ToList();
            if (idx.Count == 0 || (dir < 0 ? idx[0] == 0 : idx[idx.Count - 1] == grid.Rows.Count - 1)) return;
            var rows = idx.Select(i => grid.Rows[i]).ToList();
            if (dir > 0) rows.Reverse();
            foreach (var r in rows)
            {
                var i = r.Index;
                grid.Rows.RemoveAt(i);
                grid.Rows.Insert(i + dir, r);
            }
            Numbers();
            grid.CurrentCell = rows[0].Cells[3];
            grid.ClearSelection();
            foreach (var r in rows) r.Selected = true;
        }

        void Ok()
        {
            var l = Take();
            var bad = l.FindIndex(c => c.Name == "" || !M3u.ValidUrl(c.Url));
            if (bad >= 0)
            {
                if (!channelPage.Visible) tabs.Pick(0);
                grid.ClearSelection();
                grid.CurrentCell = grid.Rows[bad].Cells[l[bad].Name == "" ? 3 : 4];
                MessageBox.Show(this, "In Zeile " + (bad + 1) + " fehlt der Name oder der Link ist ungültig.\nLinks beginnen zum Beispiel mit rtsp:// oder http://", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var h = host.Text.Trim();
            if (h != "") Store.Host = h;
            Store.Buffer = bufferValues[buffer.SelectedIndex];
            RemoteKeys.Map = map;
            Result = l;
            DialogResult = DialogResult.OK;
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            if (Win.IsWindows) Win.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool first;
            using (var mutex = new Mutex(true, "KabelTV-Lowtec", out first))
            {
                if (!first) { MessageBox.Show("KabelTV läuft bereits.", "KabelTV"); return; }
                if (Win.IsWindows && !LoadVlc(mutex)) return;
                using (var g = Graphics.FromHwnd(IntPtr.Zero)) Ui.Scale = Math.Max(1f, g.DpiX / 96f);
                try { Store.Init(); }
                catch (Exception ex) { MessageBox.Show("Der Datenordner ist nicht verfügbar:\n" + ex.Message, "KabelTV"); return; }
                Application.Run(new MainForm());
            }
        }

        static bool LoadVlc(Mutex mutex)
        {
            var dir = Win.FindVlc();
            if (dir == null)
            {
                MessageBox.Show("KabelTV benötigt den VLC media player.\n\nBitte VLC von www.videolan.org installieren und KabelTV danach neu starten.", "KabelTV", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            var dll = Path.Combine(dir, "libvlc.dll");
            if (Win.Machine(dll) != (IntPtr.Size == 8 ? 0x8664 : 0x14c))
            {
                // 32-Bit-VLC braucht ein 32-Bit-Programm: auf die zweite .exe wechseln
                var other = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "KabelTV-32bit.exe");
                if (IntPtr.Size == 8 && File.Exists(other))
                {
                    mutex.ReleaseMutex();
                    mutex.Dispose();
                    System.Diagnostics.Process.Start(other);
                    Environment.Exit(0);
                }
                MessageBox.Show("Das installierte VLC passt nicht zu diesem Programm (32/64 Bit).\n\nBitte KabelTV-32bit.exe in denselben Ordner legen oder die 64-Bit-Version von VLC installieren.", "KabelTV", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            Win.SetDllDirectory(dir);
            if (Win.LoadLibrary(dll) != IntPtr.Zero) return true;
            MessageBox.Show("VLC konnte nicht geladen werden (Fehler " + Marshal.GetLastWin32Error() + ").\nBitte VLC neu installieren.", "KabelTV", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }
}
