using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Renci.SshNet;

namespace Capatest.Pad
{
    /// <summary>
    /// Creates a BeforeConnect callback that starts a remote socat bridge over SSH
    /// before each TCP connection attempt.
    ///
    /// Usage:
    ///   var pad = PadRtx2.CreateEthernetWithBridge("192.168.1.73", 5555);
    ///   // or with custom target/script:
    ///   var pad = PadRtx2.CreateEthernet("192.168.1.73", 5555,
    ///       SshBridgeLauncher.Create("root@192.168.1.73", "/home/root/padrtx-serial-bridge.sh"));
    ///
    /// Requirements: ssh must be available (Windows 10+ ships OpenSSH in System32\OpenSSH).
    /// Key-based auth must be configured (no interactive password prompt).
    /// </summary>
    public static class SshBridgeLauncher
    {
        /// <param name="sshTarget">SSH destination, e.g. "root@192.168.1.73"</param>
        /// <param name="scriptPath">Absolute path to the bridge script on the remote host</param>
        /// <param name="ip">The IP address of the remote host</param>
        public static Func<bool> Create(string sshTarget, int tcpPort = 5555)
        {
            string username = "root";
            string listening = $"netstat -tln | grep -q ':{tcpPort} '";
            string remoteCmd =
                "/etc/init.d/capatest-core stop >/dev/null 2>&1; " +
                $"{listening} || {{ /etc/init.d/padrtx-serial-bridge stop >/dev/null 2>&1; /etc/init.d/padrtx-serial-bridge start; }}; " +
                $"i=0; while [ $i -lt 30 ]; do {listening} && exit 0; sleep 0.1; i=$((i+1)); done; exit 1";

            return () =>
            {
                using (var client = new SshClient(sshTarget, username))
                {
                    client.ConnectionInfo.Timeout = TimeSpan.FromSeconds(5);

                    // Conectarse al servidor remoto
                    client.Connect();

                    // Ejecutar un comando
                    var command2 = client.RunCommand(remoteCmd);

                    // Desconectar
                    client.Disconnect();

                    return command2.ExitStatus == 0;
                }
            };

            //if (string.IsNullOrWhiteSpace(sshTarget))
            //{
            //    throw new ArgumentException("sshTarget must not be empty", nameof(sshTarget));
            //}
            //if (string.IsNullOrWhiteSpace(scriptPath))
            //{
            //    throw new ArgumentException("scriptPath must not be empty", nameof(scriptPath));
            //}

            //return () =>
            //{
            //    try
            //    {
            //        // Start socat only if not already running — avoids "Address already in use"
            //        // that occurs when pkill kills an existing socat but its socket is still in
            //        // TIME_WAIT when a new instance tries to bind.
            //        // "sleep 1" keeps the SSH session alive long enough for socat to reach listen().
            //        string remoteCmd =
            //            $"pidof socat > /dev/null 2>&1 || " +
            //            $"(sh {scriptPath} > /tmp/bridge.log 2>&1 & sleep 1)";

            //        // On 32-bit host processes, System32 is redirected to SysWOW64 via WOW64 and
            //        // ssh.exe is absent there. "Sysnative" is a virtual alias available to 32-bit
            //        // processes that points to the real System32 on 64-bit Windows.
            //        string windir = Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows";
            //        string sshExe = System.IO.Path.Combine(windir, "Sysnative", "OpenSSH", "ssh.exe");

            //        var psi = new ProcessStartInfo
            //        {
            //            FileName = sshExe,
            //            Arguments = $"-o StrictHostKeyChecking=no -o BatchMode=yes {sshTarget} \"{remoteCmd}\"",
            //            UseShellExecute = false,
            //            CreateNoWindow = true,
            //        };

            //        using (Process proc = Process.Start(psi))
            //        {
            //            bool exited = proc?.WaitForExit(5000) ?? true;
            //            if (!exited)
            //            {
            //                proc?.Kill();
            //                return false;
            //            }
            //            return (proc?.ExitCode ?? 0) == 0;
            //        }
            //    }
            //    catch (Exception)
            //    {
            //        return false;
            //    }
            //};
        }

        public static Func<bool> Close(string sshTarget)
        {
            string username = "root";

            using (var client = new SshClient(sshTarget, username))
            {
                // Conectarse al servidor remoto
                client.Connect();

                // Ejecutar un comando
                var command2 = client.RunCommand("/etc/init.d/padrtx-serial-bridge stop; /etc/init.d/capatest-core start");
                Console.WriteLine("Resultado:\n" + command2.Result);

                // Desconectar
                client.Disconnect();
            }

            return null;
        }



        static void RunSsh(string host, string command)
        {
            string username = "root";

            using (var client = new SshClient(host, username))
            {
                // Conectarse al servidor remoto
                client.Connect();

                // Ejecutar un comando
                var command2 = client.RunCommand("/etc/init.d/capatest-core stop; /etc/init.d/padrtx-serial-bridge start");
                Console.WriteLine("Resultado:\n" + command2.Result);

                // Desconectar
                client.Disconnect();
            }
        }
    }
}
