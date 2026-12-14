using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace ClipBridge
{
    internal static class Program
    {
        internal static string ServerUrl = "http://127.0.0.1:5033";
        internal static int RegistryPort = 5034;
        internal static string AuthHeader = string.Empty;

        internal static void LoadConfig()
        {
            string cfgPath = Path.Combine(BaseDir, "config.json");
            string user = Environment.GetEnvironmentVariable("SYNCCLIPBOARD_USER") ?? string.Empty;
            string pass = Environment.GetEnvironmentVariable("SYNCCLIPBOARD_PASS") ?? string.Empty;
            try
            {
                if (File.Exists(cfgPath))
                {
                    var ser = new JavaScriptSerializer();
                    var cfg = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(cfgPath, Encoding.UTF8));
                    if (cfg != null)
                    {
                        if (cfg.ContainsKey("serverUrl") && cfg["serverUrl"] != null)
                            ServerUrl = cfg["serverUrl"].ToString().TrimEnd('/');
                        if (cfg.ContainsKey("registryPort") && cfg["registryPort"] != null)
                        {
                            int p;
                            if (int.TryParse(cfg["registryPort"].ToString(), out p) && p > 0 && p < 65536)
                                RegistryPort = p;
                        }
                        if (cfg.ContainsKey("username") && cfg["username"] != null)
                            user = cfg["username"].ToString();
                        if (cfg.ContainsKey("password") && cfg["password"] != null)
                            pass = cfg["password"].ToString();
                    }
                }
            }
            catch { }
            AuthHeader = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(user + ":" + pass));
        }
        internal static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        internal static readonly string LastSentHashFile = Path.Combine(BaseDir, "last_sent.hash");
        internal static readonly string DeviceNameFile = Path.Combine(BaseDir, "device_name.txt");
        internal static readonly string DevicesJsonFile = Path.Combine(BaseDir, "devices.json");
        private static readonly object RegistryLock = new object();
        private static Process _serverProc;

                [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static void EnableHighDpi()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try { SetProcessDPIAware(); } catch { }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            EnableHighDpi();
            LoadConfig();
            ServicePointManager.DefaultConnectionLimit = 8;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args != null && args.Length >= 2 && string.Equals(args[0], "--send", StringComparison.OrdinalIgnoreCase))
            {
                string filePath = args[1];
                if (!File.Exists(filePath)) return;
                EnsureServerRunning();
                RegisterDeviceLocal(GetSelfDeviceName(), null);
                Application.Run(new FileSendProgressForm(filePath));
                return;
            }

            bool createdNew;
            using (var mutex = new Mutex(true, "Local\\ClipBridge_SyncClipboard_SingleInstance", out createdNew))
            {
                if (!createdNew) return;

                EnsureServerRunning();
                RegisterDeviceLocal(GetSelfDeviceName(), null);
                StartDeviceRegistryServer();
                Application.Run(new HiddenClipboardForm());

                try
                {
                    if (_serverProc != null && !_serverProc.HasExited)
                        _serverProc.Kill();
                }
                catch { }
            }
        }

        internal static string GetSelfDeviceName()
        {
            try
            {
                if (File.Exists(DeviceNameFile))
                {
                    string txt = File.ReadAllText(DeviceNameFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(txt)) return SanitizeTag(txt);
                }
                string def = SanitizeTag(Environment.MachineName);
                if (string.IsNullOrEmpty(def)) def = "PC";
                File.WriteAllText(DeviceNameFile, def, new UTF8Encoding(false));
                return def;
            }
            catch
            {
                return SanitizeTag(Environment.MachineName);
            }
        }

        internal static string SanitizeTag(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            string s = name.Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c.ToString(), "");
            s = s.Replace("__", "_").Trim();
            return s;
        }

        internal static List<string> LoadDevicesLocal()
        {
            lock (RegistryLock)
            {
                var result = new List<string>();
                try
                {
                    if (File.Exists(DevicesJsonFile))
                    {
                        string jsonStr = File.ReadAllText(DevicesJsonFile, Encoding.UTF8);
                        var ser = new JavaScriptSerializer();
                        var obj = ser.Deserialize<Dictionary<string, object>>(jsonStr);
                        if (obj != null && obj.ContainsKey("devices") && obj["devices"] is System.Collections.ArrayList)
                        {
                            var arr = (System.Collections.ArrayList)obj["devices"];
                            foreach (object item in arr)
                            {
                                if (item == null) continue;
                                string name = SanitizeTag(item.ToString());
                                if (!string.IsNullOrEmpty(name) && !ContainsIgnoreCase(result, name))
                                    result.Add(name);
                            }
                        }
                    }
                }
                catch { }
                return result;
            }
        }

        internal static void SaveDevicesLocal(List<string> devices)
        {
            lock (RegistryLock)
            {
                try
                {
                    var ser = new JavaScriptSerializer();
                    var payload = new Dictionary<string, object> { { "devices", devices } };
                    File.WriteAllText(DevicesJsonFile, ser.Serialize(payload), new UTF8Encoding(false));
                }
                catch { }
            }
        }

        internal static List<string> RegisterDeviceLocal(string name, string oldName)
        {
            lock (RegistryLock)
            {
                var devices = LoadDevicesLocal();
                string cleanOld = SanitizeTag(oldName);
                string cleanNew = SanitizeTag(name);
                if (!string.IsNullOrEmpty(cleanOld) && !string.Equals(cleanOld, cleanNew, StringComparison.OrdinalIgnoreCase))
                {
                    for (int i = devices.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(devices[i], cleanOld, StringComparison.OrdinalIgnoreCase))
                            devices.RemoveAt(i);
                    }
                }
                if (!string.IsNullOrEmpty(cleanNew) && !ContainsIgnoreCase(devices, cleanNew))
                {
                    devices.Add(cleanNew);
                }
                SaveDevicesLocal(devices);
                return devices;
            }
        }

        internal static void StartDeviceRegistryServer()
        {
            Thread t = new Thread(() =>
            {
                try
                {
                    var listener = TcpListener.Create(RegistryPort);
                    listener.Start();
                    while (true)
                    {
                        TcpClient client = listener.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(_ => HandleRegistryClient(client));
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        private static void HandleRegistryClient(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 5000;
                    client.SendTimeout = 5000;
                    using (var ns = client.GetStream())
                    {
                        byte[] buf = new byte[16384];
                        int totalRead = 0;
                        int headerEnd = -1;
                        int contentLength = 0;

                        while (totalRead < buf.Length)
                        {
                            int n = ns.Read(buf, totalRead, buf.Length - totalRead);
                            if (n <= 0) break;
                            totalRead += n;
                            string soFar = Encoding.UTF8.GetString(buf, 0, totalRead);
                            if (headerEnd < 0)
                            {
                                headerEnd = soFar.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                                if (headerEnd >= 0)
                                {
                                    string hdrs = soFar.Substring(0, headerEnd);
                                    foreach (string line in hdrs.Split(new[] { "\r\n" }, StringSplitOptions.None))
                                    {
                                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                        {
                                            int.TryParse(line.Substring("Content-Length:".Length).Trim(), out contentLength);
                                        }
                                    }
                                    int bodyBytesRead = totalRead - Encoding.UTF8.GetByteCount(soFar.Substring(0, headerEnd + 4));
                                    if (bodyBytesRead >= contentLength) break;
                                }
                            }
                            else
                            {
                                int bodyBytesRead = totalRead - Encoding.UTF8.GetByteCount(soFar.Substring(0, headerEnd + 4));
                                if (bodyBytesRead >= contentLength) break;
                            }
                        }

                        if (headerEnd < 0) return;
                        string reqText = Encoding.UTF8.GetString(buf, 0, totalRead);
                        string headerPart = reqText.Substring(0, headerEnd);
                        string bodyPart = reqText.Substring(headerEnd + 4);
                        string firstLine = headerPart.Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
                        string[] parts = firstLine.Split(' ');
                        string method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "GET";

                        var ser = new JavaScriptSerializer();
                        List<string> list;
                        if (method == "POST" || method == "PUT")
                        {
                            string newName = null;
                            string oldName = null;
                            try
                            {
                                var bodyObj = ser.Deserialize<Dictionary<string, object>>(bodyPart);
                                if (bodyObj != null)
                                {
                                    if (bodyObj.ContainsKey("name") && bodyObj["name"] != null) newName = bodyObj["name"].ToString();
                                    if (bodyObj.ContainsKey("oldName") && bodyObj["oldName"] != null) oldName = bodyObj["oldName"].ToString();
                                }
                            }
                            catch { }
                            list = RegisterDeviceLocal(newName, oldName);
                        }
                        else
                        {
                            list = LoadDevicesLocal();
                        }

                        string respJson = ser.Serialize(new Dictionary<string, object> { { "devices", list } });
                        byte[] respBytes = Encoding.UTF8.GetBytes(respJson);
                        string httpResp = "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nAccess-Control-Allow-Origin: *\r\nContent-Length: " + respBytes.Length + "\r\nConnection: close\r\n\r\n";
                        byte[] hdrBytes = Encoding.ASCII.GetBytes(httpResp);
                        ns.Write(hdrBytes, 0, hdrBytes.Length);
                        ns.Write(respBytes, 0, respBytes.Length);
                        ns.Flush();
                    }
                }
            }
            catch { }
        }

        internal static bool ContainsIgnoreCase(List<string> list, string value)
        {
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i], value, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        internal static bool TryParseTargetFileName(string rawName, out string targetDevice, out string cleanName)
        {
            targetDevice = null;
            cleanName = rawName;
            if (string.IsNullOrEmpty(rawName) || !rawName.StartsWith("__TO__", StringComparison.Ordinal))
                return false;
            int sep = rawName.IndexOf("__", 6, StringComparison.Ordinal);
            if (sep <= 6) return false;
            targetDevice = rawName.Substring(6, sep - 6);
            cleanName = rawName.Substring(sep + 2);
            if (string.IsNullOrEmpty(cleanName)) cleanName = "ReceivedFile";
            return true;
        }

        internal static void EnsureServerRunning()
        {
            if (IsPortOpen(5033)) return;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = "SyncClipboard.Server.dll",
                    WorkingDirectory = BaseDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                _serverProc = Process.Start(psi);
                for (int i = 0; i < 30; i++)
                {
                    if (IsPortOpen(5033)) break;
                    Thread.Sleep(200);
                }
            }
            catch { }
        }

        private static bool IsPortOpen(int port)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    var res = client.BeginConnect("127.0.0.1", port, null, null);
                    bool ok = res.AsyncWaitHandle.WaitOne(150);
                    if (ok && client.Connected)
                    {
                        client.EndConnect(res);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        internal static string HttpRequest(string method, string path, byte[] body, string contentType, out byte[] responseBytes)
        {
            responseBytes = null;
            var req = (HttpWebRequest)WebRequest.Create(ServerUrl + path);
            req.Method = method;
            req.Headers["Authorization"] = AuthHeader;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            req.KeepAlive = true;

            if (body != null)
            {
                if (!string.IsNullOrEmpty(contentType)) req.ContentType = contentType;
                req.ContentLength = body.Length;
                using (var rs = req.GetRequestStream())
                {
                    rs.Write(body, 0, body.Length);
                }
            }

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                if (s != null) s.CopyTo(ms);
                responseBytes = ms.ToArray();
                return Encoding.UTF8.GetString(responseBytes);
            }
        }

        internal static void HttpDownloadToFile(string path, string destFile)
        {
            var req = (HttpWebRequest)WebRequest.Create(ServerUrl + path);
            req.Method = "GET";
            req.Headers["Authorization"] = AuthHeader;
            req.Timeout = 600000;
            req.ReadWriteTimeout = 600000;
            req.KeepAlive = true;

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var fs = new FileStream(destFile, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (s != null) s.CopyTo(fs);
            }
        }

        internal static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("X2"));
                return sb.ToString();
            }
        }
    }

    internal sealed class FileSendProgressForm : Form
    {
        private readonly string _filePath;
        private readonly Label _titleLabel;
        private readonly Label _statusLabel;
        private readonly ProgressBar _progressBar;
        private readonly FlowLayoutPanel _devicePanel;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly float _scale;
        private bool _uploading = false;

        private int S(int px) { return (int)Math.Round(px * _scale); }

        public FileSendProgressForm(string filePath)
        {
            _filePath = filePath;
            AutoScaleMode = AutoScaleMode.None;
            using (var g = CreateGraphics())
            {
                _scale = g.DpiX / 96f;
                if (_scale < 1f) _scale = 1f;
            }

            Text = "SyncClipboard";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Color.FromArgb(24, 24, 28);
            ForeColor = Color.FromArgb(240, 240, 245);
            Font = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Point);

            string fileName = Path.GetFileName(filePath);
            _titleLabel = new Label
            {
                Text = fileName,
                Location = new Point(S(18), S(14)),
                Size = new Size(S(344), S(26)),
                AutoEllipsis = true,
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Regular, GraphicsUnit.Point),
                UseCompatibleTextRendering = false
            };

            _devicePanel = new FlowLayoutPanel
            {
                Location = new Point(S(18), S(48)),
                Size = new Size(S(344), S(120)),
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = Color.FromArgb(24, 24, 28)
            };

            _progressBar = new ProgressBar
            {
                Location = new Point(S(18), S(50)),
                Size = new Size(S(344), S(22)),
                Minimum = 0,
                Maximum = 100,
                Style = ProgressBarStyle.Continuous,
                Visible = false
            };

            _statusLabel = new Label
            {
                Text = "",
                Location = new Point(S(18), S(80)),
                Size = new Size(S(344), S(24)),
                ForeColor = Color.FromArgb(180, 185, 195),
                Font = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point),
                UseCompatibleTextRendering = false,
                Visible = false
            };

            Controls.Add(_titleLabel);
            Controls.Add(_devicePanel);
            Controls.Add(_progressBar);
            Controls.Add(_statusLabel);

            ClientSize = new Size(S(380), S(180));
            PopulateDevices();
        }

        private void PopulateDevices()
        {
            _devicePanel.Controls.Clear();
            string self = Program.GetSelfDeviceName();
            var all = Program.LoadDevicesLocal();
            var others = new List<string>();
            for (int i = 0; i < all.Count; i++)
            {
                if (!string.Equals(all[i], self, StringComparison.OrdinalIgnoreCase))
                    others.Add(all[i]);
            }

            if (others.Count == 0)
            {
                var lbl = new Label
                {
                    Text = "No other devices registered yet.\nOpen the app on your phone or tablet once.",
                    Size = new Size(S(330), S(46)),
                    ForeColor = Color.FromArgb(180, 185, 195),
                    Font = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point),
                    UseCompatibleTextRendering = false
                };
                var btnRefresh = CreateDeviceButton("Refresh");
                btnRefresh.BackColor = Color.FromArgb(55, 58, 66);
                btnRefresh.Click += (s, e) => PopulateDevices();
                _devicePanel.Controls.Add(lbl);
                _devicePanel.Controls.Add(btnRefresh);
                ClientSize = new Size(S(380), S(170));
                return;
            }

            foreach (string dev in others)
            {
                string target = dev;
                var btn = CreateDeviceButton(target);
                btn.Click += (s, e) => StartUploadTo(target);
                _devicePanel.Controls.Add(btn);
            }

            int h = Math.Min(280, Math.Max(116, 64 + others.Count * 48));
            _devicePanel.Height = S(h - 54);
            ClientSize = new Size(S(380), S(h));
        }

        private Button CreateDeviceButton(string text)
        {
            return new Button
            {
                Text = text,
                Size = new Size(S(336), S(40)),
                Margin = new Padding(0, 0, 0, S(8)),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Regular, GraphicsUnit.Point),
                UseCompatibleTextRendering = false,
                Cursor = Cursors.Hand,
                FlatAppearance = { BorderSize = 0 }
            };
        }

        private void StartUploadTo(string targetDevice)
        {
            if (_uploading) return;
            _uploading = true;
            _devicePanel.Visible = false;
            _progressBar.Visible = true;
            _statusLabel.Visible = true;
            _statusLabel.Text = targetDevice + " - 0%";
            ClientSize = new Size(S(380), S(122));
            ThreadPool.QueueUserWorkItem(_ => UploadFileWorker(targetDevice));
        }

        private void UpdateUi(int percent, string statusText)
        {
            if (IsDisposed) return;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    if (IsDisposed) return;
                    _progressBar.Value = Math.Max(0, Math.Min(100, percent));
                    _statusLabel.Text = statusText;
                }));
            }
            catch { }
        }

        private void UploadFileWorker(string targetDevice)
        {
            try
            {
                var fi = new FileInfo(_filePath);
                long totalBytes = fi.Length;
                string safeTarget = Program.SanitizeTag(targetDevice);
                string remoteName = "__TO__" + safeTarget + "__" + fi.Name;

                var req = (HttpWebRequest)WebRequest.Create(Program.ServerUrl + "/file/" + Uri.EscapeDataString(remoteName));
                req.Method = "PUT";
                req.Headers["Authorization"] = Program.AuthHeader;
                req.ContentType = "application/octet-stream";
                req.ContentLength = totalBytes;
                req.AllowWriteStreamBuffering = false;
                req.Timeout = 600000;
                req.ReadWriteTimeout = 600000;

                byte[] buffer = new byte[65536];
                long sent = 0;
                int lastPct = -1;

                using (var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var rs = req.GetRequestStream())
                {
                    int read;
                    while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        rs.Write(buffer, 0, read);
                        sent += read;
                        int pct = totalBytes > 0 ? (int)((sent * 100L) / totalBytes) : 100;
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            string mbSent = (sent / 1048576.0).ToString("0.0");
                            string mbTot = (totalBytes / 1048576.0).ToString("0.0");
                            UpdateUi(pct, safeTarget + " - " + mbSent + " / " + mbTot + " MB (" + pct + "%)");
                        }
                    }
                }

                using (var resp = (HttpWebResponse)req.GetResponse()) { }

                var payload = new Dictionary<string, object>
                {
                    { "type", "File" },
                    { "text", remoteName },
                    { "hasData", true },
                    { "dataName", remoteName },
                    { "size", totalBytes }
                };
                byte[] body = Encoding.UTF8.GetBytes(_json.Serialize(payload));
                byte[] dummy;
                Program.HttpRequest("PUT", "/SyncClipboard.json", body, "application/json; charset=utf-8", out dummy);

                try
                {
                    string meta = Program.HttpRequest("GET", "/SyncClipboard.json", null, null, out dummy);
                    var obj = _json.Deserialize<Dictionary<string, object>>(meta);
                    if (obj != null && obj.ContainsKey("hash") && obj["hash"] != null)
                        File.WriteAllText(Program.LastSentHashFile, obj["hash"].ToString());
                }
                catch { }

                UpdateUi(100, safeTarget + " - 100%");
                Thread.Sleep(400);
                BeginInvoke((Action)Close);
            }
            catch (Exception ex)
            {
                UpdateUi(0, "Error: " + ex.Message);
                Thread.Sleep(3500);
                try { BeginInvoke((Action)Close); } catch { }
            }
        }
    }

    internal sealed class HiddenClipboardForm : Form
    {
        private const int WM_CLIPBOARDUPDATE = 0x031D;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool AddClipboardFormatListener(IntPtr hwnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

        private readonly System.Windows.Forms.Timer _pollTimer;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private readonly object _syncLock = new object();

        private string _lastHash = string.Empty;
        private string _lastFileKey = string.Empty;
        private string _lastDownloadedFileHash = string.Empty;
        private DateTime _lastDownloadedFileUtc = DateTime.MinValue;
        private DateTime _suppressLocalUntil = DateTime.MinValue;
        private int _isPolling = 0;
        private int _isUploading = 0;

        public HiddenClipboardForm()
        {
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
            FormBorderStyle = FormBorderStyle.None;
            Opacity = 0;
            Size = new Size(0, 0);
            CreateHandle();

            ThreadPool.QueueUserWorkItem(_ => SeedInitialHash());

            _pollTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _pollTimer.Tick += (s, e) => PollServerAsync();
            _pollTimer.Start();
        }

        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(false);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            AddClipboardFormatListener(Handle);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            RemoveClipboardFormatListener(Handle);
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                OnLocalClipboardChanged();
            }
            base.WndProc(ref m);
        }

        private void SeedInitialHash()
        {
            try
            {
                byte[] raw;
                string txt = Program.HttpRequest("GET", "/SyncClipboard.json", null, null, out raw);
                var obj = _json.Deserialize<Dictionary<string, object>>(txt);
                if (obj != null && obj.ContainsKey("hash") && obj["hash"] != null)
                {
                    string sa = obj.ContainsKey("syncedAt") && obj["syncedAt"] != null ? obj["syncedAt"].ToString() : string.Empty;
                    lock (_syncLock)
                    {
                        _lastHash = obj["hash"].ToString();
                        _lastFileKey = _lastHash + "|" + sa;
                    }
                }
            }
            catch { }
        }

        private void OnLocalClipboardChanged()
        {
            if (DateTime.UtcNow < _suppressLocalUntil) return;
            if (Interlocked.Exchange(ref _isUploading, 1) == 1) return;

            try
            {
                string clipText = null;
                byte[] pngBytes = null;

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        if (Clipboard.ContainsImage())
                        {
                            using (var img = Clipboard.GetImage())
                            {
                                if (img != null)
                                {
                                    using (var ms = new MemoryStream())
                                    {
                                        img.Save(ms, ImageFormat.Png);
                                        pngBytes = ms.ToArray();
                                    }
                                }
                            }
                            break;
                        }
                        if (Clipboard.ContainsText())
                        {
                            clipText = Clipboard.GetText();
                            break;
                        }
                        break;
                    }
                    catch
                    {
                        Thread.Sleep(50);
                    }
                }

                if (pngBytes != null && pngBytes.Length > 0 && pngBytes.Length <= 20 * 1024 * 1024)
                {
                    string hash = Program.Sha256Hex(pngBytes);
                    lock (_syncLock)
                    {
                        if (hash == _lastHash) { Interlocked.Exchange(ref _isUploading, 0); return; }
                        _lastHash = hash;
                    }
                    ThreadPool.QueueUserWorkItem(_ => UploadImage(pngBytes, hash));
                    return;
                }

                if (!string.IsNullOrWhiteSpace(clipText))
                {
                    byte[] utf8 = Encoding.UTF8.GetBytes(clipText);
                    string hash = Program.Sha256Hex(utf8);
                    lock (_syncLock)
                    {
                        if (hash == _lastHash) { Interlocked.Exchange(ref _isUploading, 0); return; }
                        _lastHash = hash;
                    }
                    ThreadPool.QueueUserWorkItem(_ => UploadText(clipText, hash, utf8.Length));
                    return;
                }
            }
            catch { }

            Interlocked.Exchange(ref _isUploading, 0);
        }

        private void UploadText(string text, string hash, int size)
        {
            try
            {
                var payload = new Dictionary<string, object>
                {
                    { "type", "Text" },
                    { "text", text },
                    { "hash", hash },
                    { "hasData", false },
                    { "dataName", null },
                    { "size", size }
                };
                byte[] body = Encoding.UTF8.GetBytes(_json.Serialize(payload));
                byte[] resp;
                Program.HttpRequest("PUT", "/SyncClipboard.json", body, "application/json; charset=utf-8", out resp);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isUploading, 0);
            }
        }

        private void UploadImage(byte[] pngBytes, string hash)
        {
            try
            {
                string fileName = "Image_" + hash.Substring(0, 16) + ".png";
                byte[] resp;
                Program.HttpRequest("PUT", "/file/" + Uri.EscapeDataString(fileName), pngBytes, "application/octet-stream", out resp);

                var payload = new Dictionary<string, object>
                {
                    { "type", "Image" },
                    { "text", fileName },
                    { "hasData", true },
                    { "dataName", fileName },
                    { "size", pngBytes.Length }
                };
                byte[] body = Encoding.UTF8.GetBytes(_json.Serialize(payload));
                Program.HttpRequest("PUT", "/SyncClipboard.json", body, "application/json; charset=utf-8", out resp);

                string meta = Program.HttpRequest("GET", "/SyncClipboard.json", null, null, out resp);
                var obj = _json.Deserialize<Dictionary<string, object>>(meta);
                if (obj != null && obj.ContainsKey("hash") && obj["hash"] != null)
                {
                    string sa = obj.ContainsKey("syncedAt") && obj["syncedAt"] != null ? obj["syncedAt"].ToString() : string.Empty;
                    lock (_syncLock)
                    {
                        _lastHash = obj["hash"].ToString();
                        _lastFileKey = _lastHash + "|" + sa;
                    }
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isUploading, 0);
            }
        }

        private static string GetUniqueDesktopPath(string fileName)
        {
            string safeName = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "ReceivedFile";
            foreach (char c in Path.GetInvalidFileNameChars())
                safeName = safeName.Replace(c, '_');

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string full = Path.Combine(desktop, safeName);
            if (!File.Exists(full)) return full;

            string nameNoExt = Path.GetFileNameWithoutExtension(safeName);
            string ext = Path.GetExtension(safeName);
            for (int i = 1; i < 1000; i++)
            {
                string candidate = Path.Combine(desktop, nameNoExt + " (" + i + ")" + ext);
                if (!File.Exists(candidate)) return candidate;
            }
            return full;
        }

        private static bool IsSelfSentHash(string hash)
        {
            try
            {
                if (!File.Exists(Program.LastSentHashFile)) return false;
                string lastSent = File.ReadAllText(Program.LastSentHashFile).Trim();
                return string.Equals(lastSent, hash, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private void PollServerAsync()
        {
            if (Interlocked.Exchange(ref _isPolling, 1) == 1) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    byte[] raw;
                    string txt = Program.HttpRequest("GET", "/SyncClipboard.json", null, null, out raw);
                    var obj = _json.Deserialize<Dictionary<string, object>>(txt);
                    if (obj == null) return;

                    string remoteHash = obj.ContainsKey("hash") && obj["hash"] != null ? obj["hash"].ToString() : string.Empty;
                    string remoteType = obj.ContainsKey("type") && obj["type"] != null ? obj["type"].ToString() : string.Empty;
                    string remoteText = obj.ContainsKey("text") && obj["text"] != null ? obj["text"].ToString() : string.Empty;
                    bool hasData = obj.ContainsKey("hasData") && obj["hasData"] != null && Convert.ToBoolean(obj["hasData"]);
                    string dataName = obj.ContainsKey("dataName") && obj["dataName"] != null ? obj["dataName"].ToString() : string.Empty;

                    if (string.IsNullOrEmpty(remoteHash)) return;
                    if (remoteType == "Text" && string.IsNullOrEmpty(remoteText)) return;

                    string remoteSyncedAt = obj.ContainsKey("syncedAt") && obj["syncedAt"] != null ? obj["syncedAt"].ToString() : string.Empty;
                    string remoteFileKey = remoteHash + "|" + remoteSyncedAt;
                    lock (_syncLock)
                    {
                        if (remoteType == "File")
                        {
                            if (remoteFileKey == _lastFileKey) return;
                            if (string.Equals(remoteHash, _lastDownloadedFileHash, StringComparison.OrdinalIgnoreCase) &&
                                (DateTime.UtcNow - _lastDownloadedFileUtc).TotalSeconds < 30)
                            {
                                _lastFileKey = remoteFileKey;
                                _lastHash = remoteHash;
                                return;
                            }
                            _lastFileKey = remoteFileKey;
                            _lastHash = remoteHash;
                            _lastDownloadedFileHash = remoteHash;
                            _lastDownloadedFileUtc = DateTime.UtcNow;
                        }
                        else
                        {
                            if (remoteHash == _lastHash) return;
                            _lastHash = remoteHash;
                        }
                    }

                    if (remoteType == "Text")
                    {
                        BeginInvoke((Action)(() =>
                        {
                            try
                            {
                                _suppressLocalUntil = DateTime.UtcNow.AddSeconds(2);
                                Clipboard.SetText(remoteText);
                            }
                            catch { }
                        }));
                    }
                    else if (remoteType == "Image" && hasData && !string.IsNullOrEmpty(dataName))
                    {
                        byte[] imgBytes;
                        Program.HttpRequest("GET", "/file/" + Uri.EscapeDataString(dataName), null, null, out imgBytes);
                        if (imgBytes != null && imgBytes.Length > 0)
                        {
                            BeginInvoke((Action)(() =>
                            {
                                try
                                {
                                    using (var ms = new MemoryStream(imgBytes))
                                    using (var img = Image.FromStream(ms))
                                    {
                                        _suppressLocalUntil = DateTime.UtcNow.AddSeconds(2);
                                        Clipboard.SetImage(img);
                                    }
                                }
                                catch { }
                            }));
                        }
                    }
                    else if (remoteType == "File" && hasData && !string.IsNullOrEmpty(dataName))
                    {
                        if (IsSelfSentHash(remoteHash)) return;

                        string targetDev, cleanName;
                        if (Program.TryParseTargetFileName(dataName, out targetDev, out cleanName))
                        {
                            string self = Program.GetSelfDeviceName();
                            if (!string.Equals(targetDev, self, StringComparison.OrdinalIgnoreCase))
                                return;
                        }
                        else
                        {
                            cleanName = dataName;
                        }

                        string destPath = GetUniqueDesktopPath(cleanName);
                        Program.HttpDownloadToFile("/file/" + Uri.EscapeDataString(dataName), destPath);

                        BeginInvoke((Action)(() =>
                        {
                            try
                            {
                                _suppressLocalUntil = DateTime.UtcNow.AddSeconds(2);
                                var files = new StringCollection();
                                files.Add(destPath);
                                Clipboard.SetFileDropList(files);
                            }
                            catch { }
                        }));
                    }
                }
                catch
                {
                    Program.EnsureServerRunning();
                }
                finally
                {
                    Interlocked.Exchange(ref _isPolling, 0);
                }
            });
        }
    }
}


