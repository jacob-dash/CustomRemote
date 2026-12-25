// Checks the saved settings and the certificate check against a stand-in for Sunshine.
// Run test.cmd: it builds into a temporary folder and touches neither the app nor your saved PCs.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace CustomRemote
{
    // Answers every request with {"status":true} and keeps what it was sent.
    class FakeSunshine
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        public X509Certificate2 Cert;
        public Action BeforeHandshake;
        public readonly List<string> Seen = new List<string>();

        public int WebPort { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }

        public FakeSunshine(X509Certificate2 cert)
        {
            Cert = cert;
            listener.Start();
            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    TcpClient c = listener.AcceptTcpClient();
                    try { Serve(c); } catch { } finally { c.Close(); }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        void Serve(TcpClient c)
        {
            c.ReceiveTimeout = 3000;
            if (BeforeHandshake != null) BeforeHandshake();
            using (SslStream s = new SslStream(c.GetStream()))
            {
                s.AuthenticateAsServer(Cert, false, SslProtocols.Tls12, false);
                StringBuilder text = new StringBuilder();
                byte[] buf = new byte[4096];
                while (text.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) < 0)
                {
                    int n = s.Read(buf, 0, buf.Length);
                    if (n <= 0) return;
                    text.Append(Encoding.ASCII.GetString(buf, 0, n));
                }
                lock (Seen) Seen.Add(text.ToString());
                byte[] reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 15\r\nConnection: close\r\n\r\n{\"status\":true}");
                s.Write(reply, 0, reply.Length);
                s.Flush();
            }
        }

        public static X509Certificate2 NewCert()
        {
            using (RSA key = RSA.Create())
            {
                key.KeySize = 2048;
                CertificateRequest rq = new CertificateRequest("CN=Sunshine Gamestream Host", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (X509Certificate2 c = rq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)))
                    return new X509Certificate2(c.Export(X509ContentType.Pfx, "x"), "x");
            }
        }
    }

    static class Tests
    {
        static int failed;

        static void Check(bool ok, string what)
        {
            Console.WriteLine((ok ? "ok      " : "FAILED  ") + what);
            if (!ok) failed++;
        }

        static string Try(RemoteHost h, string method, string body)
        {
            try { return Sunshine.Http(h, method, "/api/config", body, 5000); }
            catch (Exception ex) { return "error: " + ex.Message; }
        }

        static void Certificates()
        {
            FakeSunshine pc = new FakeSunshine(FakeSunshine.NewCert());
            RemoteHost h = new RemoteHost();
            h.Address = "127.0.0.1"; h.Port = pc.WebPort - 1; h.User = "customremote"; h.Password = "secret";
            int saved = 0;
            Sunshine.CertificateSaved = delegate { saved++; };

            Check(Try(h, "GET", null) == "{\"status\":true}", "the first certificate is accepted");
            Check(h.Cert.Length == 64 && saved == 1, "and remembered");
            Check(Try(h, "POST", "{}") == "{\"status\":true}" && saved == 1, "the same certificate is accepted again");

            int before = pc.Seen.Count;
            pc.Cert = FakeSunshine.NewCert();
            string known = h.Cert;
            Check(Try(h, "GET", null) == "error: " + Sunshine.OtherCertificate, "another certificate is refused (GET)");
            Check(Try(h, "POST", "{\"a\":1}") == "error: " + Sunshine.OtherCertificate, "another certificate is refused (POST)");
            Thread.Sleep(200);
            Check(pc.Seen.Count == before, "and it is never sent the password");
            Check(h.Cert == known && h.OtherCert.Length == 64 && saved == 1, "the remembered certificate stays");

            RemoteHost moved = new RemoteHost();
            moved.Address = "127.0.0.1"; moved.Port = h.Port; moved.User = "customremote"; moved.Password = "secret";
            pc.BeforeHandshake = delegate { lock (moved) moved.Address = "another-pc"; };
            Try(moved, "GET", null);
            pc.BeforeHandshake = null;
            Check(moved.Cert == "" && pc.Seen.Count == before, "an answer from the old address is not remembered for a new one");

            h.Cert = h.OtherCert;   // what "Trust this PC's new certificate" does
            Check(Try(h, "GET", null) == "{\"status\":true}" && h.OtherCert == "", "a newly trusted certificate is accepted");
        }

        static void Saving()
        {
            File.WriteAllText(Config.File, "{ \"fps\": 120, \"hosts\": [ { \"name\": \"Desk\", \"address\": \"pc1\", \"user\": \"customremote\", " +
                "\"password\": \"pläin \\\"text\", \"app\": \"Desktop\", \"paired\": true }, { \"name\": \"Bare\", \"address\": \"pc2\", \"user\": \"\", \"password\": \"\" } ] }");
            Settings s = Config.Load();
            Check(s.Hosts.Count == 2 && s.Hosts[0].Password == "pläin \"text" && s.Hosts[0].Paired && s.Fps == 120, "an old settings file loads");
            string text = File.ReadAllText(Config.File);
            Check(text.IndexOf("in \\\"text") < 0 && text.IndexOf("\"password\"") < 0, "and its plain-text password is gone at once");

            s.Hosts[0].Cert = "AB12";
            Config.Save(s);
            s = Config.Load();
            Check(s.Hosts[0].Password == "pläin \"text" && s.Hosts[0].Cert == "AB12" && s.Hosts[0].HasApi, "password and certificate come back");
            Check(s.Hosts[1].Password == "" && !s.Hosts[1].HasApi, "a PC without a password stays without one");
            Check(!File.Exists(Config.File + ".part"), "no half-written file is left");

            string foreign = Convert.ToBase64String(new byte[200]);
            File.WriteAllText(Config.File, "{ \"hosts\": [ { \"address\": \"pc1\", \"user\": \"customremote\", \"passwordProtected\": \"" + foreign + "\" } ] }");
            s = Config.Load();
            Check(s.Hosts.Count == 1 && s.Hosts[0].Password == "" && !s.Hosts[0].HasApi, "a password of another account does not open, and nothing is sent");
            Config.Save(s);
            Check(File.ReadAllText(Config.File).IndexOf(foreign) >= 0, "and is not thrown away");
        }

        static int Main()
        {
            Saving();
            Certificates();
            Console.WriteLine(failed == 0 ? "all passed" : failed + " failed");
            return failed == 0 ? 0 : 1;
        }
    }
}
