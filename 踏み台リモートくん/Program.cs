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





namespace 踏み台リモートくん
{
    class Program
    {
        public static readonly string settingFilePath = Path.Combine(Directory.GetCurrentDirectory(), "settings.json");
        static void Main(string[] args)
        {
            Settings setting = new Settings();

            //Console.WriteLine(Message.MARO + Environment.NewLine);

            Console.WriteLine(Message.startMsg);

            if (File.Exists(settingFilePath) == false)
            {
                Console.WriteLine(Message.error);
                Console.WriteLine("exeと同階層に「settings.json」がありません。");
                Console.WriteLine(Environment.NewLine + "終了するには何かキーを入力...");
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


            try
            {
                var connectionInfo = new PasswordConnectionInfo(setting.FIRST_HOP_HOST,
                                                                setting.FIRST_HOP_PORT,
                                                                setting.SSH_USERNAME1,
                                                                setting.SSH_PASSWORD1);

                var client = new SshClient(connectionInfo);
                client.Connect();

                var forward = new ForwardedPortLocal(setting.LOCAL_HOST,
                                                     (uint)setting.LOCAL_PORT,
                                                     setting.REMOTE_IP,
                                                     (uint)setting.REMOTE_PORT);
                client.AddForwardedPort(forward);
                forward.Start();

                //スレッド実行
                Thread t = new Thread(new ThreadStart(connectRDP));
                t.Start();

                Console.WriteLine( Environment.NewLine+Environment.NewLine+Message.connecting);

                //メッセージ
                Console.WriteLine(Message.disconnectWarning);

                Console.WriteLine(Environment.NewLine +
                                 "何かキーを入力すると終了します。" + Environment.NewLine +
                                 "（「Console.ReadKey();」で止めているため・・・）");

                Console.ReadKey();

            }
            catch (Exception ex)
            {
                Console.WriteLine(Message.error);
                Console.WriteLine("SSH接続～ポートフォワードで失敗");
                Console.WriteLine(ex.Message);

                Console.WriteLine(Environment.NewLine + "終了するには何かキーを入力...");
                Console.ReadKey();
                return;
            }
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
                Console.WriteLine("「" + RDP_FILE_PATH + "」の実行で失敗");
                Console.WriteLine(ex.Message);

                Console.WriteLine(Environment.NewLine + "終了するには何かキーを入力...");
                Console.ReadKey();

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


    }
}
