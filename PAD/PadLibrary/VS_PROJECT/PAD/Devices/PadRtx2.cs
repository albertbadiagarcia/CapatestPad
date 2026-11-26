using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Capatest.Pad
{
    public sealed class PadRtx2 : PadDevice, IWeightScaleDevice, IDacOutputDevice
    {
        private readonly PadRtx2Protocol _rtx2Protocol;
        private IReadOnlyList<WeightReading> _weightReadings = new[]
        {
            WeightReading.Invalid, WeightReading.Invalid, WeightReading.Invalid, WeightReading.Invalid
        };
        private IReadOnlyList<DacReading> _dacReadings = new[] { new DacReading(0), new DacReading(0) };
        private int _fastAcqNextIndex;
        private readonly Queue<string> _pendingNvsKeys = new Queue<string>();
        private readonly object _nvsListLock = new object();
        private List<NvsEntry> _nvsListBuffer;

        // NVS key under which the firmware stores the accumulated service time (time in use).
        // Raw u32 value; unit (seconds/minutes) to be confirmed with the firmware.
        public const string ServiceTimeNvsKey = "service_time";
        public const string SerialNumberNvsKey = "serial_num";

        public IReadOnlyList<WeightReading> WeightReadings
        {
            get { return _weightReadings; }
        }
        public IReadOnlyList<DacReading> DacReadings
        {
            get { return _dacReadings; }
        }
        public string FirmwareVersion { get; private set; }

        public event Action<IReadOnlyList<WeightReading>> WeightChanged;
        public event Action FastAcquisitionCompleted;
        public event Action<string> VersionReceived;
        public event Action<string, uint?> NvsValueReceived;
        public event Action<IReadOnlyList<NvsEntry>> NvsListReceived;
        public event Action<string> ConsoleTextReceived;

        // Raised when the service-time value (see ServiceTimeNvsKey) is received after a QueryServiceTime() call.
        // The uint carries the raw NVS value (unit to be confirmed with the firmware).
        public event Action<uint> ServiceTimeReceived;

        public event Action<uint> SerialNumberReceived;
        public event Action SerialNumberNotFound;

        // Raised when the firmware uptime is received after a QueryUptime() call. The uint carries
        // milliseconds since boot (firmware u32; wraps around every ~49.7 days).
        public event Action<uint> UptimeReceived;

        public PadRtx2(string portName, int baudRate = 115200)
            : this(new SerialTransport { Address = portName, Port = baudRate }, new PadRtx2Protocol()) { }

        public static PadRtx2 CreateEthernet(string ipAddress, int tcpPort = 1999, Func<bool> beforeConnect = null)
        {
            PadRtx2Protocol protocol = new PadRtx2Protocol();
            return new PadRtx2(new TcpStreamTransport { Address = ipAddress, Port = tcpPort, BeforeConnect = beforeConnect }, protocol);
        }

        public static PadRtx2 CreateEthernetWithBridge(string ipAddress, int tcpPort = 5555)
        {
            return CreateEthernet(
                ipAddress,
                tcpPort,
                SshBridgeLauncher.Create($"{ipAddress}", tcpPort));
        }

        public static void CloseEthernetBridge(string ipAddress, int tcpPort = 5555)
        {
            SshBridgeLauncher.Close($"{ipAddress}");
        }

        private PadRtx2(ITransport transport, PadRtx2Protocol protocol)
            : base(transport, protocol)
        {
            _rtx2Protocol = protocol;
        }

        public bool Connect(int pollingIntervalMs = 200)
        {
            return base.Connect(Counters_Mode.All_Frequency, pollingIntervalMs);
        }

        protected override void OnStatusParsed(PadData data, byte[] rawFrame)
        {
            ConsoleTextReceived?.Invoke(Encoding.ASCII.GetString(rawFrame).TrimEnd('\r', '\n'));
            IReadOnlyList<WeightReading> weights;
            IReadOnlyList<DacReading> dacs;
            if (_rtx2Protocol.TryGetCachedExtended(out weights, out dacs))
            {
                _weightReadings = weights;
                _dacReadings = dacs;
                WeightChanged?.Invoke(weights);
            }
        }

        public void SetDac(int channel, double volts)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildSetDac(channel, volts));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void SetDacRaw(int channel, int raw12)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildSetDacRaw(channel, raw12));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void ClearDac()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildClearDac());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        protected override void OnUnrecognizedFrame(byte[] frame)
        {
            if (frame == null || frame.Length == 0)
            {
                return;
            }

            if (frame.Length >= 12 &&
                frame[0] == 0x41 && frame[1] == 0x44 && frame[2] == 0x46 && frame[3] == 0x31)
            {
                OnFastPacket(frame);
                return;
            }

            string line = Encoding.ASCII.GetString(frame).Trim();
            if (line.Length > 0)
            {
                OnTextLine(line);
            }
        }

        private void OnFastPacket(byte[] frame)
        {
            int count = frame[8] | (frame[9] << 8);
            int expectedLen = 12 + count * 16;
            if (count == 0 || frame.Length < expectedLen)
            {
                return;
            }

            int firstIndex = frame[4] | (frame[5] << 8) | (frame[6] << 16) | (frame[7] << 24);
            int flags = frame[10] | (frame[11] << 8);

            if (firstIndex != _fastAcqNextIndex)
            {
                Log(Log_Level.Warning, $"ADC fast gap: expected index {_fastAcqNextIndex}, got {firstIndex}");
            }
            _fastAcqNextIndex = firstIndex + count;

            List<List<double>> channels = new List<List<double>>(8);
            for (int c = 0; c < 8; c++)
            {
                channels.Add(new List<double>(count));
            }
            for (int s = 0; s < count; s++)
            {
                int frameOffset = 12 + s * 16;
                for (int ch = 0; ch < 8; ch++)
                {
                    short raw = (short)(frame[frameOffset + ch * 2] | (frame[frameOffset + ch * 2 + 1] << 8));
                    channels[ch].Add(raw * 10.0 / 65536.0);
                }
            }
            OnFastData(channels);

            if ((flags & 0x0002) != 0)
            {
                Log(Log_Level.Error, "ADC fast acquisition error reported by firmware");
            }
            if ((flags & 0x0001) != 0)
            {
                _fastAcqNextIndex = 0;
                FastAcquisitionCompleted?.Invoke();
            }
        }

        private void OnTextLine(string line)
        {
            IReadOnlyList<NvsEntry> completedList = null;
            lock (_nvsListLock)
            {
                if (_nvsListBuffer != null)
                {
                    // Skip the command echo ("capatest> nvs list") and the "key type len seq" header
                    // that precede the entries.
                    if (_rtx2Protocol.IsNvsListHeader(line) ||
                        line.IndexOf("nvs list", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return;
                    }
                    string entryKey;
                    if (_rtx2Protocol.TryParseNvsListEntry(line, out entryKey))
                    {
                        // The listing carries no value, only key/type/len/seq.
                        _nvsListBuffer.Add(new NvsEntry(entryKey, null));
                        return;
                    }
                    // Any other line (e.g. the "keys: N" footer) terminates the listing.
                    completedList = _nvsListBuffer.AsReadOnly();
                    _nvsListBuffer = null;
                }
            }
            if (completedList != null)
            {
                NvsListReceived?.Invoke(completedList);
            }

            string version;
            if (_rtx2Protocol.TryParseVersionLine(line, out version))
            {
                FirmwareVersion = version;
                VersionReceived?.Invoke(version);
                return;
            }

            uint uptimeMs;
            if (_rtx2Protocol.TryParseUptimeLine(line, out uptimeMs))
            {
                UptimeReceived?.Invoke(uptimeMs);
                return;
            }

            string nvsKey;
            uint? nvsValue;
            if (_rtx2Protocol.TryParseNvsLine(line, out nvsKey, out nvsValue))
            {
                DequeuePendingNvsKey(nvsKey);
                NvsValueReceived?.Invoke(nvsKey, nvsValue);
                if (nvsValue.HasValue && string.Equals(nvsKey, ServiceTimeNvsKey, StringComparison.Ordinal))
                {
                    ServiceTimeReceived?.Invoke(nvsValue.Value);
                }
                if (nvsValue.HasValue && string.Equals(nvsKey, SerialNumberNvsKey, StringComparison.Ordinal))
                {
                    SerialNumberReceived?.Invoke(nvsValue.Value);
                }
                return;
            }

            if (line.StartsWith("nvs: key not found", StringComparison.OrdinalIgnoreCase))
            {
                string pendingKey = null;
                lock (_pendingNvsKeys)
                {
                    if (_pendingNvsKeys.Count > 0)
                    {
                        pendingKey = _pendingNvsKeys.Dequeue();
                    }
                }
                if (pendingKey != null)
                {
                    NvsValueReceived?.Invoke(pendingKey, null);
                    if (string.Equals(pendingKey, SerialNumberNvsKey, StringComparison.Ordinal))
                    {
                        SerialNumberNotFound?.Invoke();
                    }
                }
            }
            else
            {
                ConsoleTextReceived?.Invoke(line);
            }
        }

        public bool Romboot()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildRomboot());
                return true;
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
                return false;
            }
        }

        public void QueryVersion()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildVersion());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        // Requests the accumulated service time (time in use) the firmware keeps in NVS.
        // The result arrives asynchronously through the ServiceTimeReceived event
        // (and also through the generic NvsValueReceived event, keyed by ServiceTimeNvsKey).
        public void QueryServiceTime()
        {
            NvsGet(ServiceTimeNvsKey);
        }

        public void QuerySerialNumber()
        {
            NvsGet(SerialNumberNvsKey);
        }

        private void DequeuePendingNvsKey(string key)
        {
            lock (_pendingNvsKeys)
            {
                if (_pendingNvsKeys.Count > 0 && string.Equals(_pendingNvsKeys.Peek(), key, StringComparison.Ordinal))
                {
                    _pendingNvsKeys.Dequeue();
                }
            }
        }

        // Requests the firmware uptime (milliseconds since boot). The result arrives
        // asynchronously through the UptimeReceived event.
        public void QueryUptime()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildUptime());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void ConsoleCommand(string command)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildConsoleCommand(command));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void NvsGet(string key)
        {
            try
            {
                lock (_pendingNvsKeys)
                {
                    _pendingNvsKeys.Enqueue(key);
                }
                Transport.Send(_rtx2Protocol.BuildNvsGet(key));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void NvsSetU32(string key, uint value)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildNvsSetU32(key, value));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void NvsDel(string key)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildNvsDel(key));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void NvsList()
        {
            try
            {
                lock (_nvsListLock)
                {
                    _nvsListBuffer = new List<NvsEntry>();
                }
                Transport.Send(_rtx2Protocol.BuildNvsList());
            }
            catch (Exception ex)
            {
                lock (_nvsListLock)
                {
                    _nvsListBuffer = null;
                }
                Log(Log_Level.Error, ex.Message);
            }
        }

        #region Load Cell Calibration

        public bool LoadCellZero(int channel, int raw)
        {
            return TrySendLoadCell(_rtx2Protocol.BuildLoadCellZero(channel, raw));
        }

        public bool LoadCellPercent(int channel, int percent, int raw)
        {
            return TrySendLoadCell(_rtx2Protocol.BuildLoadCellPercent(channel, percent, raw));
        }

        public bool LoadCellClear(int channel)
        {
            bool zeroDeleted = TrySendLoadCell(_rtx2Protocol.BuildNvsDel(PadRtx2Protocol.LoadCellZeroKey(channel)));
            bool percentDeleted = TrySendLoadCell(_rtx2Protocol.BuildNvsDel(PadRtx2Protocol.LoadCellPercentKey(channel)));
            return zeroDeleted && percentDeleted;
        }

        private bool TrySendLoadCell(byte[] command)
        {
            try
            {
                Transport.Send(command);
                return true;
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
                return false;
            }
        }

        #endregion Load Cell Calibration

        // Writes an IPv4 address on the board's OLED display (firmware 'ip' command, e.g.
        // "ip 192.168.1.50"), typically the address of the host the board is wired to so an
        // operator can read it off the machine. It only displays: nothing on the board is
        // reconfigured, and in particular this is not how the device's own address is changed
        // (see ChangeAddress, which does not apply to the RTX2 anyway).
        //
        // The display is volatile, so the address has to be re-sent after anything that resets
        // the board.
        //
        // The address is validated here rather than on the board: a malformed value would be
        // swallowed by the firmware console with no reply, which is indistinguishable from a
        // command that never arrived.
        public void ShowIpOnOled(string ip)
        {
            try
            {
                IPAddress parsed;
                if (!IPAddress.TryParse(ip, out parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
                {
                    Log(Log_Level.Error, $"ip: '{ip}' is not a valid IPv4 address");
                    return;
                }

                Transport.Send(_rtx2Protocol.BuildShowIp(parsed.ToString()));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void SetWatchdog(int seconds)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildWatchdog(seconds));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void DisableWatchdog()
        {
            SetWatchdog(0);
        }

        public void SetOledScreen(int n)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildOledScreen(n));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void ShowOledText(int line, string text)
        {
            try
            {
                if (line < 0 || line > 4)
                {
                    Log(Log_Level.Error, $"oled: line {line} is out of range (0..4)");
                    return;
                }

                Transport.Send(_rtx2Protocol.BuildOledText(line, text));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void ClearOled()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildOledClear());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void InitOled()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildOledInit());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void ShowOledLogo()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildOledLogo());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public static string FindPort()
        {
            return ScanPorts()
                .Where(p => p.Score > 0)
                .OrderByDescending(p => p.Score)
                .Select(p => p.PortName)
                .FirstOrDefault();
        }

        public static IReadOnlyList<string> FindPorts()
        {
            return ScanPorts()
                .Where(p => p.Score > 0)
                .OrderByDescending(p => p.Score)
                .Select(p => p.PortName)
                .ToList();
        }

        private static List<PortCandidate> ScanPorts()
        {
            var results = new List<PortCandidate>();
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT Caption, DeviceID, Manufacturer FROM Win32_PnPEntity WHERE Caption LIKE '%(COM%'"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        string caption = obj["Caption"]?.ToString() ?? string.Empty;
                        string deviceId = obj["DeviceID"]?.ToString() ?? string.Empty;
                        string manufacturer = obj["Manufacturer"]?.ToString() ?? string.Empty;

                        var portMatch = Regex.Match(caption, @"\(COM(\d+)\)");
                        if (!portMatch.Success)
                        {
                            continue;
                        }
                        string portName = "COM" + portMatch.Groups[1].Value;

                        var vidMatch = Regex.Match(deviceId, @"VID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
                        var pidMatch = Regex.Match(deviceId, @"PID_([0-9A-Fa-f]{4})", RegexOptions.IgnoreCase);
                        int? vid = vidMatch.Success ? (int?)Convert.ToInt32(vidMatch.Groups[1].Value, 16) : null;
                        int? pid = pidMatch.Success ? (int?)Convert.ToInt32(pidMatch.Groups[1].Value, 16) : null;

                        string text = string.Join(" ", caption, deviceId, manufacturer).ToLowerInvariant();
                        results.Add(new PortCandidate(portName, RatePort(text, manufacturer, vid, pid)));
                    }
                }
            }
            catch
            {
                // WMI unavailable (non-Windows or access denied): score by device-file prefix.
                foreach (string name in System.IO.Ports.SerialPort.GetPortNames())
                {
                    int score = 0;
                    if (name.StartsWith("/dev/ttyACM"))
                    {
                        score = 5; // USB CDC (PadRTX2 via PC USB)
                    }
                    else if (name.StartsWith("/dev/ttyAMA") || name.StartsWith("/dev/ttyAML"))
                    {
                        score = 3; // ARM hardware UART (SOM / embedded board)
                    }
                    else if (name.StartsWith("/dev/ttyUSB"))
                    {
                        score = 2; // USB-serial adapter
                    }
                    else if (name.StartsWith("/dev/ttyS"))
                    {
                        score = 1; // Generic Linux serial
                    }
                    results.Add(new PortCandidate(name, score));
                }
            }
            return results;
        }

        private static int RatePort(string text, string manufacturer, int? vid, int? pid)
        {
            int score = 0;
            if (vid == 0x0483)
            {
                score += 8; // STMicroelectronics VID
            }
            if (vid != null && pid != null)
            {
                score += 3; // Any real USB device
            }
            string mfr = manufacturer.ToLowerInvariant();
            if (mfr.Contains("stmicroelectronics") || mfr.Contains("stmicro") || mfr.Contains("smiletronix"))
            {
                score += 6;
            }
            if (text.Contains("stm32") || text.Contains("stmicroelectronics") ||
                text.Contains("stlink") || text.Contains("usb serial device"))
            {
                score += 4;
            }
            if (text.Contains("usb") || text.Contains("cdc") || text.Contains("serial"))
            {
                score += 1;
            }
            if (text.Contains("bluetooth"))
            {
                score -= 5;
            }
            return score;
        }

        private struct PortCandidate
        {
            public readonly string PortName;
            public readonly int Score;
            public PortCandidate(string portName, int score) { PortName = portName; Score = score; }
        }

        public void LedOff()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildLedOff());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        // Sets one of the firmware's preset colours with its animation ("led blue fast"). The
        // equivalent of SetLed for the named form; use SetLed when the exact RGB value matters.
        //
        // The LED is volatile like the OLED: anything that resets the board takes it back to the
        // firmware default, so a caller using it as a state indicator has to re-send it on
        // reconnection.
        public void SetLedColor(Led_Colors color, Led_Blink_Modes blink = Led_Blink_Modes.Fixed)
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildSetLedColor(color, blink));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void SetLedCycle()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildLedCycle());
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void Stop_Polling()
        {
            try
            {
                Transport.StopPolling();
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void Start_Polling()
        {
            try
            {
                Transport.StartPolling();
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void StartFastAdc(int frequencyHz, int samples = -1)
        {
            try
            {
                _fastAcqNextIndex = 0;
                Transport.StopPolling();
                Transport.Send(_rtx2Protocol.BuildAdcFastStart(frequencyHz, samples));
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }

        public void StopFastAdc()
        {
            try
            {
                Transport.Send(_rtx2Protocol.BuildAdcFastStop());
                Transport.StartPolling();
            }
            catch (Exception ex)
            {
                Log(Log_Level.Error, ex.Message);
            }
        }
    }
}
