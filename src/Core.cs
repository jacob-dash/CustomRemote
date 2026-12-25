// CustomRemote - a tray launcher for viewing/controlling other PCs.
//
// Streaming is done by Sunshine (on each remote PC) and Moonlight (on this PC).
// This file is the non-visual core: settings and the Sunshine web API.
// The window and tray icon are in App.cs.
//
// Written for the C# 5 compiler that ships with Windows (see build.cmd), so it
// avoids newer syntax on purpose.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

[assembly: AssemblyTitle("CustomRemote")]
[assembly: AssemblyProduct("CustomRemote")]
[assembly: AssemblyVersion("0.1.0.0")]

namespace CustomRemote
{
    class RemoteMonitor
    {
        public string Id;       // Sunshine device_id, used as output_name
        public string Name;
        public int Width, Height;
        public bool Primary, Active;
        public bool Virtual;    // a virtual screen (no physical monitor), which can take any size
    }

    class RemoteHost
    {
        public string Name = "", Address = "", User = "", Password = "", App = "Desktop";
        public int Port = 47989;
        public string SealedPassword = "";   // saved password this Windows account could not open; kept as it was
        public string Cert = "";             // saved: SHA-256 of the Sunshine certificate this PC is known by
        public string OtherCert = "";        // a different certificate it showed since; not trusted until the owner says so

        // Live state, filled in by background refreshes.
        public bool Online;
        public List<RemoteMonitor> Monitors;
        public string CurrentOutput = "";
        public string ApiError;
        public DateTime MonitorsAt = DateTime.MinValue;
        public int Refreshing;
        public Process Viewer;   // the open remote screen for this PC, if any
        public bool Paired;      // saved: this PC has been paired with that host
        public bool Busy;
        public string Status;    // progress text while connecting
        public string Error;     // last connect error

        public bool HasApi { get { return !string.IsNullOrEmpty(User) && Password.Length > 0; } }
        public string WebUrl { get { return "https://" + Address + ":" + (Port + 1); } }
        public string StreamAddress { get { return Port == 47989 ? Address : Address + ":" + Port; } }
    }

    class Settings
    {
        public string Moonlight = "", Resolution = "", ExtraArgs = "";
        public int Fps = 60, Bitrate = 0;
        public bool FreeMouse = true;    // true: mouse can leave to your other monitors; false: locked in, for games
        public bool LowLatency = true;   // show frames the moment they arrive
        public bool Wifi = true;         // ask the host for extra error correction, to ride out Wi-Fi packet loss
        public bool Clipboard = true;    // share copied text with the remote PC while connected
        public bool Stats = false;       // on-screen latency numbers
        public List<RemoteHost> Hosts = new List<RemoteHost>();
    }

    static class Json
    {
        static JavaScriptSerializer S()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            return s;
        }
        public static object Parse(string text) { return S().DeserializeObject(text); }
        public static string Write(object o) { return S().Serialize(o); }

        public static object Get(object obj, string key)
        {
            Dictionary<string, object> d = obj as Dictionary<string, object>;
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v;
            return null;
        }
        public static string Str(object obj, string key, string def)
        {
            object v = Get(obj, key);
            return v == null ? def : Convert.ToString(v, CultureInfo.InvariantCulture);
        }
        public static int Int(object obj, string key, int def)
        {
            int n;
            return int.TryParse(Str(obj, key, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out n) ? n : def;
        }
        public static bool Bool(object obj, string key)
        {
            return string.Equals(Str(obj, key, ""), "true", StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---------------------------------------------------------------- config

    static class Config
    {
        public static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static readonly string File = Path.Combine(Dir, "hosts.json");

        public static Settings Load()
        {
            Settings s = new Settings();
            if (!System.IO.File.Exists(File)) { Save(s); return s; }
            object root = Json.Parse(System.IO.File.ReadAllText(File));
            s.Moonlight = Json.Str(root, "moonlight", "");
            s.Resolution = Json.Str(root, "resolution", "");
            s.ExtraArgs = Json.Str(root, "extraArgs", "");
            s.Fps = Json.Int(root, "fps", 60);
            s.Bitrate = Json.Int(root, "bitrate", 0);
            s.FreeMouse = Json.Str(root, "freeMouse", "true").ToLower() != "false";
            s.LowLatency = Json.Str(root, "lowLatency", "true").ToLower() != "false";
            s.Stats = Json.Bool(root, "stats");
            s.Clipboard = Json.Str(root, "clipboard", "true").ToLower() != "false";
            s.Wifi = Json.Str(root, "wifi", "true").ToLower() != "false";
            bool plain = false;
            IEnumerable hosts = Json.Get(root, "hosts") as IEnumerable;
            if (hosts != null)
            {
                foreach (object o in hosts)
                {
                    RemoteHost h = new RemoteHost();
                    h.Address = Json.Str(o, "address", "").Trim();
                    if (h.Address.Length == 0) continue;
                    h.Name = Json.Str(o, "name", h.Address);
                    h.User = Json.Str(o, "user", "");
                    h.Password = Json.Str(o, "password", "");   // plain text, from before passwords were protected
                    string locked = Json.Str(o, "passwordProtected", "");
                    if (locked.Length > 0)
                    {
                        string open = Secret.Unprotect(locked);
                        if (open != null) h.Password = open; else h.SealedPassword = locked;
                    }
                    else if (h.Password.Length > 0) plain = true;
                    h.Cert = Json.Str(o, "cert", "");
                    h.App = Json.Str(o, "app", "Desktop");
                    h.Port = Json.Int(o, "port", 47989);
                    h.Paired = Json.Bool(o, "paired");
                    s.Hosts.Add(h);
                }
            }
            if (plain) try { Save(s); } catch { }   // replace the plain text now, not at the next change
            return s;
        }

        static readonly object saving = new object();

        public static void Save(Settings s)
        {
            lock (saving) SaveNow(s);
        }

        static void SaveNow(Settings s)
        {
            StringBuilder b = new StringBuilder();
            b.AppendLine("{");
            b.AppendLine("  \"moonlight\": " + Json.Write(s.Moonlight) + ",");
            b.AppendLine("  \"resolution\": " + Json.Write(s.Resolution) + ",");
            b.AppendLine("  \"fps\": " + s.Fps + ",");
            b.AppendLine("  \"bitrate\": " + s.Bitrate + ",");
            b.AppendLine("  \"freeMouse\": " + (s.FreeMouse ? "true" : "false") + ",");
            b.AppendLine("  \"lowLatency\": " + (s.LowLatency ? "true" : "false") + ",");
            b.AppendLine("  \"stats\": " + (s.Stats ? "true" : "false") + ",");
            b.AppendLine("  \"clipboard\": " + (s.Clipboard ? "true" : "false") + ",");
            b.AppendLine("  \"wifi\": " + (s.Wifi ? "true" : "false") + ",");
            b.AppendLine("  \"extraArgs\": " + Json.Write(s.ExtraArgs) + ",");
            b.AppendLine("  \"hosts\": [");
            for (int i = 0; i < s.Hosts.Count; i++)
            {
                RemoteHost h = s.Hosts[i];
                b.Append("    { \"name\": " + Json.Write(h.Name) + ", \"address\": " + Json.Write(h.Address));
                if (h.Port != 47989) b.Append(", \"port\": " + h.Port);
                b.Append(", \"user\": " + Json.Write(h.User));
                b.Append(", \"passwordProtected\": " + Json.Write(h.Password.Length > 0 ? Secret.Protect(h.Password) : h.SealedPassword));
                b.Append(", \"cert\": " + Json.Write(h.Cert));
                b.Append(", \"app\": " + Json.Write(h.App) + ", \"paired\": " + (h.Paired ? "true" : "false") + " }");
                b.AppendLine(i < s.Hosts.Count - 1 ? "," : "");
            }
            b.AppendLine("  ]");
            b.AppendLine("}");
            // Whole or not at all: a crash halfway must not cost the saved PCs.
            string part = File + ".part";
            System.IO.File.WriteAllText(part, b.ToString());
            if (System.IO.File.Exists(File)) System.IO.File.Replace(part, File, null);
            else System.IO.File.Move(part, File);
        }
    }

    // Encrypts with a key Windows keeps for this Windows account (DPAPI): the settings file is
    // of no use to another account or on another PC.
    static class Secret
    {
        static readonly byte[] Purpose = Encoding.UTF8.GetBytes("CustomRemote.password.v1");

        public static string Protect(string text)
        {
            return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), Purpose, DataProtectionScope.CurrentUser));
        }

        // Null when it was saved by another account or PC, or is damaged.
        public static string Unprotect(string text)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), Purpose, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return null; }
            catch (FormatException) { return null; }
        }
    }

    // ------------------------------------------------------- Sunshine web API

    class CertificateRefused : Exception
    {
        public CertificateRefused() : base(Sunshine.OtherCertificate) { }
    }

    static class Sunshine
    {
        public const string OtherCertificate = "this PC shows a different certificate than before. If you reinstalled Sunshine on it, open Edit and trust the new one";

        static Sunshine()
        {
            // Old .NET defaults don't include modern TLS; Sunshine needs 1.2 or 1.3.
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; }
            catch { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
        }

        // Called (on a background thread) when a PC's certificate was seen and remembered for the first time.
        public static Action CertificateSaved;

        // Sunshine makes its own certificate, so no authority vouches for it. The first one a PC
        // shows is remembered, and from then on only that one is accepted. This runs before the
        // password is sent, so another device answering at that address does not get it.
        static bool Known(RemoteHost h, string address, X509Certificate cert)
        {
            if (cert == null) return false;
            string seen;
            using (SHA256 sha = SHA256.Create()) seen = BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", "");
            lock (h)
            {
                // Edited while this request was under way: it says nothing about the new address.
                if (h.Address != address) return false;
                if (h.Cert.Length > 0)
                {
                    bool same = string.Equals(h.Cert, seen, StringComparison.OrdinalIgnoreCase);
                    h.OtherCert = same ? "" : seen;
                    return same;
                }
                h.Cert = seen;
            }
            Action saved = CertificateSaved;
            if (saved != null) saved();
            return true;
        }

        public static string Http(RemoteHost h, string method, string path, string body, int timeoutMs)
        {
            string address, url;
            lock (h) { address = h.Address; url = h.WebUrl; }
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url + path);
            req.Method = method;
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Proxy = null;
            req.KeepAlive = false;
            req.AllowAutoRedirect = false;
            bool refused = false;
            req.ServerCertificateValidationCallback = delegate(object o, X509Certificate cert, X509Chain chain, System.Net.Security.SslPolicyErrors errors)
            {
                refused = !Known(h, address, cert);
                return !refused;
            };
            req.Headers["Authorization"] = "Basic " +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(h.User + ":" + h.Password));
            if (body != null)
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                req.ContentType = "application/json";
                req.ContentLength = data.Length;
                try { using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length); }
                catch (WebException) { if (refused) throw new CertificateRefused(); throw; }
            }
            else if (method != "GET") req.ContentLength = 0;

            try
            {
                using (WebResponse resp = req.GetResponse())
                using (StreamReader r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return r.ReadToEnd();
            }
            catch (WebException) { if (refused) throw new CertificateRefused(); throw; }
        }

        public static Dictionary<string, object> GetConfig(RemoteHost h)
        {
            string text = Http(h, "GET", "/api/config", null, 5000);
            Dictionary<string, object> d = null;
            try { d = Json.Parse(text) as Dictionary<string, object>; } catch { }
            if (d == null) throw new Exception("unexpected reply (has Sunshine's first-time setup been done?)");
            return d;
        }

        // Sunshine has no "list displays" endpoint, but it logs the list at startup.
        public static List<RemoteMonitor> ParseDisplays(string log)
        {
            const string marker = "Currently available display devices:";
            int at = log.LastIndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return null;
            int start = log.IndexOf('[', at + marker.Length);
            if (start < 0) return null;

            int depth = 0, end = -1;
            bool inString = false;
            for (int i = start; i < log.Length; i++)
            {
                char c = log[i];
                if (inString)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inString = false;
                }
                else if (c == '"') inString = true;
                else if (c == '[' || c == '{') depth++;
                else if (c == ']' || c == '}')
                {
                    depth--;
                    if (depth == 0) { end = i; break; }
                }
            }
            if (end < 0) return null;

            IEnumerable items;
            string json = log.Substring(start, end - start + 1);
            try { items = Json.Parse(json) as IEnumerable; }
            catch
            {
                // Tolerate unescaped backslashes in device paths such as \\.\DISPLAY1.
                json = System.Text.RegularExpressions.Regex.Replace(json, @"\\\\|\\(?![""/bfnrtu])",
                    delegate(System.Text.RegularExpressions.Match m) { return @"\\"; });
                try { items = Json.Parse(json) as IEnumerable; }
                catch { return null; }
            }
            if (items == null) return null;

            List<RemoteMonitor> list = new List<RemoteMonitor>();
            foreach (object o in items)
            {
                RemoteMonitor m = new RemoteMonitor();
                m.Id = Json.Str(o, "device_id", "");
                if (m.Id.Length == 0) continue;
                m.Name = Json.Str(o, "friendly_name", "");
                if (m.Name.Length == 0) m.Name = Json.Str(o, "display_name", "").Replace("\\\\.\\", "");
                if (m.Name.Length == 0) m.Name = "Display";
                m.Virtual = System.Text.RegularExpressions.Regex.IsMatch(m.Name, "VDD|MTT|Virtual|IDD",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                object info = Json.Get(o, "info");
                if (info != null)
                {
                    m.Active = true;
                    m.Primary = Json.Bool(info, "primary");
                    object res = Json.Get(info, "resolution");
                    m.Width = Json.Int(res, "width", 0);
                    m.Height = Json.Int(res, "height", 0);
                }
                list.Add(m);
            }
            return list;
        }

        public static bool PortOpen(string address, int port, int timeoutMs)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult r = c.BeginConnect(address, port, null, null);
                    if (!r.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    c.EndConnect(r);
                    return true;
                }
            }
            catch { return false; }
        }

        public static string Explain(Exception ex)
        {
            WebException we = ex as WebException;
            if (we != null)
            {
                HttpWebResponse r = we.Response as HttpWebResponse;
                if (r != null && r.StatusCode == HttpStatusCode.Unauthorized) return "wrong Sunshine username or password";
                if (r != null && r.StatusCode == HttpStatusCode.Forbidden) return "Sunshine refused this PC (web UI is limited to the LAN)";
                if (we.Status == WebExceptionStatus.Timeout) return "Sunshine did not answer";
            }
            return ex.Message;
        }
    }
}
