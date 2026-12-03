using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using System.IO;
using System.Diagnostics;
using Renci.SshNet;
using System.Threading;
using Newtonsoft.Json;
using System.Runtime.InteropServices;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Renci.SshNet.Common;





namespace 踏み台リモートくん
{
    class Program
    {
        // Windows APIをインポートする
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        private const uint SWP_NOSIZE = 0x0001; // ウィンドウのサイズを変更しない
        private const uint SWP_NOZORDER = 0x0004; // Zオーダーを変更しない


        // RECT構造体
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }




        public static readonly string settingFilePath = Path.Combine(Directory.GetCurrentDirectory(), "settings.json");
        static void Main(string[] args)
        {
            // コンソールの高さを40行に設定
            Console.WindowHeight = 52;

            // コンソールウィンドウのハンドルを取得
            IntPtr consoleWindow = GetConsoleWindow();

            // デスクトップの解像度を取得
            int screenWidth = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width;
            int screenHeight = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Height;

            // コンソールウィンドウの現在の位置とサイズを取得
            GetWindowRect(consoleWindow, out RECT rect);
            int consoleWidth = rect.Right - rect.Left;
            int consoleHeight = rect.Bottom - rect.Top;

            // 中央に配置する位置を計算
            int posX = (screenWidth / 2) - (consoleWidth / 2);
            int posY = (screenHeight / 2) - (consoleHeight / 2);

            // コンソールウィンドウの位置を中央に設定
            SetWindowPos(consoleWindow, HWND_TOP, posX, posY, 0, 0, SWP_NOSIZE | SWP_NOZORDER);



            Settings setting = new Settings();

            //Console.WriteLine(Message.MARO + Environment.NewLine);

            Console.WriteLine(Message.startMsg);
            //WriteCentered(Message.startMsg);

            if (File.Exists(settingFilePath) == false)
            {
                Console.WriteLine(Message.error);
                Console.WriteLine("             exeと同階層に「settings.json」がありません。");
                Console.WriteLine(Environment.NewLine + "             終了するには何かキーを入力...");
                Console.ReadKey();
                return;
            }
            else
            {
                try
                {
                    setting = JsonConvert.DeserializeObject<Settings>(File.ReadAllText(settingFilePath));
                }
                catch (Exception ex)
                {
                    Console.WriteLine(Message.error);
                    Console.WriteLine(ex.Message);
                    Console.WriteLine(Environment.NewLine + "終了するには何かキーを入力...");
                    Console.ReadKey();
                    return;
                }
            }


            _setting = setting;

            // ネットワーク変化の監視（Wi-Fi⇔LTE切替、接続先Wi-Fi変更など）
            NetworkChange.NetworkAddressChanged += (s, e) => OnNetworkEvent();
            NetworkChange.NetworkAvailabilityChanged += (s, e) => OnNetworkEvent();

            // SSH接続・ポートフォワードの維持（切断時は自動で再接続）
            var manager = new Thread(TunnelLoop) { IsBackground = true };
            manager.Start();

            // キー入力では終了しない。コンソールを閉じるまで動き続ける。
            // 管理スレッドが終わるのは、再接続を諦めたときだけ。
            manager.Join();

            if (_gaveUp)
            {
                Environment.ExitCode = 1;
                Console.ReadKey(true); // エラー表示を読めるよう、キー入力まで待つ
            }
            Teardown();
            StopFrontListener();
        }

        // ===== 自動再接続の設定値 =====
        // 方針: Wi-Fi/LTE切替などでSSHが死んだときに、ポートフォワードを作り直すだけ。
        //       余計な通信（生存確認コマンド等）や、RDPの再起動は行わない。

        /// <summary>切断検知（または初回接続失敗）からこの時間リトライして駄目なら終了する</summary>
        static readonly TimeSpan RETRY_LIMIT = TimeSpan.FromMinutes(3);
        /// <summary>SSH接続1回あたりのタイムアウト</summary>
        static readonly TimeSpan CONNECT_TIMEOUT = TimeSpan.FromSeconds(8);
        /// <summary>リトライ間隔(秒)。リトライ回数に応じて順に使い、最後の値を以降も使う</summary>
        static readonly int[] RETRY_DELAYS_SEC = { 2, 2, 2, 5, 7, 10 };
        /// <summary>ネットワーク変化の通知が、この時間途切れるまで待ってから作り直す(ミリ秒)</summary>
        const int NETWORK_SETTLE_MS = 3000;
        /// <summary>再接続直後は、この時間は次の作り直しを行わない(ミリ秒)</summary>
        const int COOLDOWN_MS = 10000;

        // ===== ローカルポートの中継（保留）の仕組み =====
        // mstscが接続するLOCAL_HOST:LOCAL_PORTは、このツール自身が常に待ち受ける（ポートは閉じない）。
        // SSHのポートフォワードは内部用の空きポート(127.0.0.1)に作り、受けた接続をそこへ中継する。
        // トンネルが落ちている間に来た接続は、切らずに保留し、復旧したら中継を始める。
        // （mstscの自動再接続の回数が、復旧前に使い切られるのを防ぐため）
        static TcpListener _frontListener;
        static volatile int _backendPort = 0;
        /// <summary>トンネルが使える状態のとき、Setされている</summary>
        static readonly ManualResetEvent _ready = new ManualResetEvent(false);

        static Settings _setting;
        static SshClient _client;
        static ForwardedPortLocal _forward;
        static string _netSnapshot = string.Empty;
        static int _generation = 0;
        static long _lastNetEventTicks = 0;
        static volatile bool _errored = false;
        static volatile bool _gaveUp = false;
        static readonly ManualResetEvent _stopEvent = new ManualResetEvent(false);
        static readonly AutoResetEvent _wake = new AutoResetEvent(false);
        static readonly object _logLock = new object();

        static void Log(string msg)
        {
            lock (_logLock)
            {
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg);
            }
        }

        /// <summary>ネットワーク変化の通知を受けたとき</summary>
        static void OnNetworkEvent()
        {
            Interlocked.Exchange(ref _lastNetEventTicks, DateTime.UtcNow.Ticks);
            // 経路が変わったら、既存のトンネルはもう頼れないので、新しい接続は保留に回す
            try { if (GetNetworkSnapshot() != _netSnapshot) _ready.Reset(); } catch (Exception) { }
            _wake.Set();
        }

        /// <summary>接続の確立に失敗したときの例外（どの段階で失敗したかを保持）</summary>
        class TunnelOpenException : Exception
        {
            public string Stage { get; private set; }
            public TunnelOpenException(string stage, Exception inner) : base(inner.Message, inner)
            {
                Stage = stage;
            }
        }

        /// <summary>
        /// 接続→待機→作り直し を繰り返す管理ループ（唯一の接続・破棄の実行元）
        /// </summary>
        static void TunnelLoop()
        {
            bool firstDone = false;
            if (!StartFrontListener()) return;
            while (!_stopEvent.WaitOne(0))
            {
                if (!ConnectWithRetry(firstDone ? "再接続" : "接続")) return;

                if (_stopEvent.WaitOne(0))
                {
                    Teardown();
                    return;
                }

                if (!firstDone)
                {
                    firstDone = true;
                    PrintInfo();
                    //スレッド実行（RDPは初回のみ起動。以降はRDP自身の自動再接続に任せる）
                    Thread t = new Thread(new ThreadStart(connectRDP));
                    t.Start();
                }
                else
                {
                    Log("再接続しました。ポートフォワードを復旧しました。");
                }

                DateTime cooldownEnd = DateTime.UtcNow.AddMilliseconds(COOLDOWN_MS);
                WaitUntilRebuildNeeded(cooldownEnd);
                Teardown();
            }
        }

        /// <summary>
        /// 作り直しが必要になるまで待つ。戻ったら作り直す（または終了要求）。
        /// きっかけ: ①IPアドレス/ゲートウェイの変化 ②SSH.NETからのエラー通知（受け身。こちらからは通信しない）
        /// </summary>
        static void WaitUntilRebuildNeeded(DateTime cooldownEnd)
        {
            while (true)
            {
                if (_stopEvent.WaitOne(0)) return;

                bool netChanged = GetNetworkSnapshot() != _netSnapshot;
                if (netChanged || _errored)
                {
                    Log(netChanged ? "ネットワークの変化を検知しました。" : "SSH切断を検知しました。");
                    _ready.Reset(); // 復旧するまで、新しい接続は保留にする

                    // 再接続直後のクールダウン中は待つ
                    TimeSpan remain = cooldownEnd - DateTime.UtcNow;
                    if (remain > TimeSpan.Zero && _stopEvent.WaitOne(remain)) return;

                    // ネットワークの切替が落ち着く（通知が途切れる）まで待つ
                    // （SSHエラーが先に届いた場合も、直後のIP変化で二重に作り直さないよう同様に待つ）
                    while (true)
                    {
                        long last = Interlocked.Read(ref _lastNetEventTicks);
                        if (_stopEvent.WaitOne(NETWORK_SETTLE_MS)) return;
                        if (last == Interlocked.Read(ref _lastNetEventTicks)) break;
                    }

                    // 落ち着いた時点の状態で再判定する
                    if (GetNetworkSnapshot() != _netSnapshot || _errored)
                    {
                        Log("ポートフォワードを再接続します。");
                        return;
                    }
                    Log("ネットワークの状態が元に戻ったため、再接続は行いません。");
                    _ready.Set(); // 既存のトンネルをそのまま使う（保留していた接続を再開）
                    continue;
                }

                int i = WaitHandle.WaitAny(new WaitHandle[] { _stopEvent, _wake });
                if (i == 0) return;
            }
        }

        /// <summary>
        /// 接続できるまでリトライする。RETRY_LIMITを超えたら諦める。
        /// </summary>
        /// <returns>true: 接続成功 / false: 諦めた・または終了要求</returns>
        static bool ConnectWithRetry(string label)
        {
            DateTime start = DateTime.UtcNow;
            int retryCount = 0;
            bool notified = false;
            DateTime lastDetailLog = DateTime.UtcNow;
            while (true)
            {
                if (_stopEvent.WaitOne(0)) return false;
                try
                {
                    OpenTunnel();
                    return true;
                }
                catch (SshAuthenticationException ex)
                {
                    // 認証エラーはリトライしても直らない
                    GiveUp("SSH認証に失敗しました: " + ex.Message);
                    return false;
                }
                catch (Exception ex)
                {
                    TimeSpan elapsed = DateTime.UtcNow - start;
                    var toe = ex as TunnelOpenException;
                    Exception inner = toe != null ? toe.InnerException : ex;
                    string stage = toe != null ? toe.Stage : "不明";
                    string detail = "段階: " + stage + "／" + DescribeException(inner);
                    if (elapsed > RETRY_LIMIT)
                    {
                        GiveUp(((int)RETRY_LIMIT.TotalMinutes) + "分間リトライしましたが" + label + "できませんでした。" +
                               Environment.NewLine + "最後のエラー（" + detail + "）");
                        return false;
                    }
                    // 回線切替直後の一時的なエラーは正常な動作なので、ログは控えめにする
                    if (!notified)
                    {
                        Log("ネットワークの復帰を待っています。自動でリトライします（最大" + (int)RETRY_LIMIT.TotalMinutes + "分）");
                        notified = true;
                        lastDetailLog = DateTime.UtcNow;
                    }
                    else if (DateTime.UtcNow - lastDetailLog >= TimeSpan.FromSeconds(30))
                    {
                        Log("リトライ中です（" + (int)elapsed.TotalSeconds + "秒経過／" + detail + "）");
                        lastDetailLog = DateTime.UtcNow;
                    }
                    // ネットワーク変化の通知があれば待たずに即リトライ
                    WaitHandle.WaitAny(new WaitHandle[] { _stopEvent, _wake }, RETRY_DELAYS_SEC[Math.Min(retryCount, RETRY_DELAYS_SEC.Length - 1)] * 1000);
                    retryCount++;
                }
            }
        }

        /// <summary>例外の種類・SocketErrorCodeを含めた説明文</summary>
        static string DescribeException(Exception ex)
        {
            string s = ex.GetType().Name;
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                var se = e as SocketException;
                if (se != null)
                {
                    s += "/" + se.SocketErrorCode + "(" + se.ErrorCode + ")";
                    break;
                }
            }
            return s + ": " + ex.Message;
        }

        /// <summary>SSH接続してポートフォワードを開始する。失敗時は後始末して例外を投げる</summary>
        static void OpenTunnel()
        {
            string snapshot = GetNetworkSnapshot();
            int gen = Interlocked.Increment(ref _generation);
            _errored = false;

            SshClient client = null;
            ForwardedPortLocal forward = null;
            string stage = "SSH接続";
            int backendPort = 0;
            try
            {
                var connectionInfo = new PasswordConnectionInfo(_setting.FIRST_HOP_HOST,
                                                                _setting.FIRST_HOP_PORT,
                                                                _setting.SSH_USERNAME1,
                                                                _setting.SSH_PASSWORD1);
                connectionInfo.Timeout = CONNECT_TIMEOUT;

                client = new SshClient(connectionInfo);
                client.ErrorOccurred += (s, e) =>
                {
                    // 古い世代のイベントは無視
                    if (gen != Volatile.Read(ref _generation)) return;
                    if (_errored) return;
                    Log("SSHエラーを検知: " + e.Exception.Message);
                    _ready.Reset();
                    _errored = true;
                    _wake.Set();
                };
                client.Connect();

                stage = "ポート待受開始";
                // 内部用の空きポート(127.0.0.1)に作る。mstscが接続する本来のポートは別途常時待ち受けている
                backendPort = GetFreeLoopbackPort();
                forward = new ForwardedPortLocal("127.0.0.1",
                                                 (uint)backendPort,
                                                 _setting.REMOTE_IP,
                                                 (uint)_setting.REMOTE_PORT);
                // 個別の転送先接続の失敗はSSH全体の切断とは限らないのでログのみ
                forward.Exception += (s, e) =>
                {
                    if (gen != Volatile.Read(ref _generation)) return;
                    Log("フォワードで例外: " + e.Exception.Message);
                };
                client.AddForwardedPort(forward);
                forward.Start();
            }
            catch (Exception ex)
            {
                SafeDispose(forward, client);
                if (ex is SshAuthenticationException) throw;
                throw new TunnelOpenException(stage, ex);
            }

            _client = client;
            _forward = forward;
            _netSnapshot = snapshot;
            _backendPort = backendPort;
            // 接続している間にネットワークが変わっていたら、使えない可能性が高いのでSetしない
            // （管理ループが変化を検知して作り直す）
            if (GetNetworkSnapshot() == snapshot && !_errored)
                _ready.Set(); // 保留していた接続の中継を始める
        }

        /// <summary>空いているローカルポートを1つ選ぶ</summary>
        static int GetFreeLoopbackPort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            try { return ((IPEndPoint)l.LocalEndpoint).Port; }
            finally { l.Stop(); }
        }

        /// <summary>mstscが接続するLOCAL_HOST:LOCAL_PORTの待ち受けを開始する（プログラム終了まで閉じない）</summary>
        static bool StartFrontListener()
        {
            try
            {
                IPAddress addr;
                if (!IPAddress.TryParse(_setting.LOCAL_HOST, out addr))
                {
                    addr = null;
                    foreach (IPAddress a in Dns.GetHostAddresses(_setting.LOCAL_HOST))
                    {
                        if (a.AddressFamily == AddressFamily.InterNetwork) { addr = a; break; }
                    }
                    if (addr == null) throw new InvalidOperationException("LOCAL_HOSTを解決できません: " + _setting.LOCAL_HOST);
                }
                _frontListener = new TcpListener(addr, _setting.LOCAL_PORT);
                _frontListener.Start();
            }
            catch (Exception ex)
            {
                GiveUp("ローカルポート(" + _setting.LOCAL_HOST + ":" + _setting.LOCAL_PORT + ")を待ち受けできません: " + ex.Message);
                return false;
            }
            var t = new Thread(AcceptLoop) { IsBackground = true };
            t.Start();
            return true;
        }

        static void StopFrontListener()
        {
            try { if (_frontListener != null) _frontListener.Stop(); } catch (Exception) { }
        }

        static void AcceptLoop()
        {
            while (!_stopEvent.WaitOne(0))
            {
                TcpClient c;
                try
                {
                    c = _frontListener.AcceptTcpClient();
                }
                catch (Exception ex)
                {
                    // リスナー停止（終了処理）なら抜ける。一時的なエラーなら受付を続ける
                    var se = ex as SocketException;
                    if (_stopEvent.WaitOne(0) || ex is ObjectDisposedException || ex is InvalidOperationException ||
                        (se != null && se.SocketErrorCode == SocketError.Interrupted))
                        return;
                    Log("接続の受付でエラー（継続します）: " + ex.Message);
                    if (_stopEvent.WaitOne(200)) return;
                    continue;
                }
                var t = new Thread(() => HandleClient(c)) { IsBackground = true };
                t.Start();
            }
        }

        /// <summary>mstscからの接続1本を、トンネルが使えるまで保留し、使えたら中継する</summary>
        static void HandleClient(TcpClient client)
        {
            TcpClient backend = null;
            try
            {
                client.NoDelay = true;
                DateTime deadline = DateTime.UtcNow + RETRY_LIMIT;
                bool held = false;
                while (backend == null)
                {
                    if (!_ready.WaitOne(0))
                    {
                        if (!held)
                        {
                            held = true;
                            Log("接続を保留しました（トンネル復旧待ち）。");
                        }
                        TimeSpan remain = deadline - DateTime.UtcNow;
                        if (remain <= TimeSpan.Zero) { Log("復旧しなかったため、保留していた接続を切断しました。"); return; }
                        int i = WaitHandle.WaitAny(new WaitHandle[] { _stopEvent, _ready }, remain);
                        if (i == 0) return;
                        if (i == WaitHandle.WaitTimeout) continue;
                    }

                    var b = new TcpClient();
                    try
                    {
                        b.NoDelay = true;
                        b.Connect(IPAddress.Loopback, _backendPort);
                        backend = b;
                    }
                    catch (Exception)
                    {
                        b.Close();
                        // トンネルが落ちた直後などは少し待って再判定
                        if (DateTime.UtcNow > deadline) return;
                        if (_stopEvent.WaitOne(300)) return;
                    }
                }
                if (held) Log("保留していた接続の中継を再開しました。");
                Pipe(client, backend);
            }
            catch (Exception)
            {
            }
            finally
            {
                try { client.Close(); } catch (Exception) { }
                try { if (backend != null) backend.Close(); } catch (Exception) { }
            }
        }

        /// <summary>双方向にデータを中継する。どちらかが閉じたら両方閉じて戻る</summary>
        static void Pipe(TcpClient a, TcpClient b)
        {
            Task t1 = Task.Run(() => CopyStream(a, b));
            Task t2 = Task.Run(() => CopyStream(b, a));
            Task.WaitAny(t1, t2);
            try { a.Close(); } catch (Exception) { }
            try { b.Close(); } catch (Exception) { }
        }

        static void CopyStream(TcpClient from, TcpClient to)
        {
            try
            {
                from.GetStream().CopyTo(to.GetStream());
            }
            catch (Exception)
            {
            }
        }

        /// <summary>現在のIPv4アドレスとゲートウェイの一覧を文字列化（変化の検知用）</summary>
        static string GetNetworkSnapshot()
        {
            var parts = new List<string>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                            parts.Add(nic.Id + " ip=" + ua.Address);
                    }
                    foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                            parts.Add(nic.Id + " gw=" + gw.Address);
                    }
                }
            }
            catch (Exception)
            {
                // 取得に失敗した場合は空扱い
            }
            parts.Sort(StringComparer.Ordinal);
            return string.Join("|", parts);
        }

        static void Teardown()
        {
            _ready.Reset();
            SafeDispose(_forward, _client);
            _forward = null;
            _client = null;
        }

        static void SafeDispose(ForwardedPortLocal forward, SshClient client)
        {
            try { if (forward != null) forward.Stop(); } catch (Exception) { }
            try { if (forward != null) forward.Dispose(); } catch (Exception) { }
            try { if (client != null) client.Dispose(); } catch (Exception) { }
        }

        static void GiveUp(string reason)
        {
            _gaveUp = true;
            lock (_logLock)
            {
                Console.WriteLine(Message.error);
                Console.WriteLine(reason);
                Console.WriteLine("ポートフォワードを終了します。");
                Console.WriteLine(Environment.NewLine + "終了するには何かキーを入力...");
                try { Console.Beep(); } catch (Exception) { }
            }
        }

        /// <summary>接続情報などの表示（初回接続成功後）</summary>
        static void PrintInfo()
        {
                Console.WriteLine( Environment.NewLine+Environment.NewLine+Message.connecting);
                Console.WriteLine("");
                //接続情報
                Console.WriteLine("                        ******************** 接続情報 ********************");
                Console.WriteLine("");
                Console.WriteLine("　　                     　　　　//ローカル設定");
                Console.WriteLine("                         　　　　LOCAL_HOST： " + _setting.LOCAL_HOST);
                Console.WriteLine("                         　　　　LOCAL_PORT： " + _setting.LOCAL_PORT);
                Console.WriteLine("");
                Console.WriteLine("                         　　　　//接続先PC");
                Console.WriteLine("                         　　　　REMOTE_IP： " + _setting.REMOTE_IP);
                Console.WriteLine("                         　　　　REMOTE_PORT： " + _setting.REMOTE_PORT);
                Console.WriteLine("");
                Console.WriteLine("                         　　　　//踏み台サーバ");
                Console.WriteLine("                         　　　　FIRST_HOP_HOST： " + _setting.FIRST_HOP_HOST);
                Console.WriteLine("                         　　　　FIRST_HOP_PORT： " + _setting.FIRST_HOP_PORT);
                //Console.WriteLine("  SSH_USERNAME1： " + _setting.SSH_USERNAME1);
                //Console.WriteLine("  SSH_PASSWORD1： " + _setting.SSH_PASSWORD1);
                Console.WriteLine("");
                Console.WriteLine("                        *************************************************");
                Console.WriteLine("");
                Console.WriteLine("");

                //メッセージ
                Console.WriteLine(Message.disconnectWarning);





                Console.WriteLine("");
                Console.WriteLine("");

        }

        /// <summary>
        /// リモートデスクトップの起動
        /// </summary>
        public static void connectRDP()
        {
            string RDP_FILE_PATH = Path.Combine(Directory.GetCurrentDirectory(), "remote.rdp");
            try
            {
                var p = new Process();
                p.StartInfo = new ProcessStartInfo(RDP_FILE_PATH)
                {
                    UseShellExecute = true
                };
                p.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine(Message.error);
                Console.WriteLine("             「" + RDP_FILE_PATH + "」の実行で失敗");
                Console.WriteLine(ex.Message);

                Console.WriteLine(Environment.NewLine + "             （ポートフォワードは維持されています。終了するには何かキーを入力...）");

                return;
            }
        }

        public class Settings
        {
            //ローカル設定
            public string LOCAL_HOST { get; set; } = string.Empty;
            public int LOCAL_PORT { get; set; } = 0;

            //接続先PCの設定
            public string REMOTE_IP { get; set; } = string.Empty;
            public int REMOTE_PORT { get; set; } = 0;

            //踏み台サーバの設定
            public string FIRST_HOP_HOST { get; set; } = string.Empty;
            public int FIRST_HOP_PORT { get; set; } = 0;
            public string SSH_USERNAME1 { get; set; } = string.Empty;
            public string SSH_PASSWORD1 { get; set; } = string.Empty;


        }
        /// <summary>
        /// 指定したテキストをコンソールの中央に表示する
        /// </summary>
        /// <param name="message">表示するメッセージ</param>
        static void WriteCentered(string message)
        {
            // 現在のコンソールウィンドウの幅を取得
            int consoleWidth = Console.WindowWidth;
            // メッセージの長さを取得
            int messageLength = message.Length;
            // メッセージの左側に表示する空白の数を計算
            int spaces = (consoleWidth - messageLength) / 2;
            // 空白を追加してメッセージを表示
            Console.WriteLine(new string(' ', spaces) + message);
        }

    }
}
