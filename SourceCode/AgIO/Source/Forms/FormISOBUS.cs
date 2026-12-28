using AgLibrary.Isobus;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AgIO
{
    public partial class FormISOBUS : Form
    {
        // TODO: separate the logic in this Form into another class
        private Process aogTaskControllerProcess;

        // ---- Mode UDP (IsoBridge) ----
        // Nom d'adaptateur reconnu par le TC : --can_adapter=ISOBridge --can_channel=<IP du PCB>
        // (le port 9200 est integre au TC, il ne se passe pas en argument)
        private const string UdpAdapterName = "ISOBridge";

        public Func<string> AutoIpProvider;                   // fourni par FormLoop
        public event Action StateChanged;                     // pour la tuile ISOBUS

        private TextBox txtUdpIp;
        private DateTime lastSendFailUtc = DateTime.MinValue;
        private bool linkBad;
        private CheckBox chkUdpAuto;
        private FlowLayoutPanel pnlTcOptions;   // rangee propre : le panneau CAN Adapter du Designer est trop petit (242x69)
        private ComboBox cboxTcMode;       // Automatique / Manuel
        private CheckBox chkTecu;          // TECU virtuel AOG
        private ComboBox cboxTcInstance;   // 0 a 7 (actif seulement en manuel)
        private bool stopRequested;

        public bool IsRunning => aogTaskControllerProcess != null && !aogTaskControllerProcess.HasExited;
        public bool WaitingForIp { get; private set; }
        public bool LinkBad => linkBad;   // TC lance mais le PCB ne repond pas
        public bool StoppedUnexpectedly { get; private set; }

        // ---- What the implement says of its sections (a spreader's pattern), heard on the ISOBridge next to the TC ----
        public Action<byte[]> SendImplementToAog;             // set by FormLoop: the data of PGN 248
        private readonly LiveGeometry implementGeometry = new LiveGeometry();
        private readonly LiveRates implementRates = new LiveRates();
        private volatile bool ratesHeard;
        private DateTime lastRatesSentUtc = DateTime.MinValue;
        private IsoBridgeClient implementListener;
        private volatile bool implementChanged;
        private DateTime lastImplementSentUtc = DateTime.MinValue;

        private void StartImplementListener(string ip)
        {
            StopImplementListener();
            try
            {
                implementListener = new IsoBridgeClient(System.Net.IPAddress.Parse(ip), "AgIO-epandeur",
                    (id, packet, at, length) =>
                    {
                        if (length != 8) return;
                        if (implementRates.Heard(id, packet, at)) ratesHeard = true;
                        else if (implementGeometry.Heard(id, packet, at)) implementChanged = true;
                    });
            }
            catch (System.Net.Sockets.SocketException ex) { AppendLog(">>> Ecoute de l'outil impossible : " + ex.Message); }
        }

        private void StopImplementListener()
        {
            implementListener?.Dispose();
            implementListener = null;
            implementGeometry.Clear();
            implementRates.Clear();
        }

        // At once after a change (when the implement has finished saying it), and every 2 s for an AgOpenGPS started later
        private void SendImplement()
        {
            if (implementListener == null) return;
            // The rates it applies: about once a second, for the map of what was applied
            if (ratesHeard && (DateTime.UtcNow - lastRatesSentUtc).TotalMilliseconds >= 400)
            {
                ratesHeard = false;
                lastRatesSentUtc = DateTime.UtcNow;
                foreach (byte[] message in implementRates.Pack()) SendImplementToAog?.Invoke(message);
            }
            bool due = (DateTime.UtcNow - lastImplementSentUtc).TotalSeconds >= 2;
            if (!due && !(implementChanged && implementGeometry.Quiet)) return;
            implementChanged = false;
            lastImplementSentUtc = DateTime.UtcNow;
            foreach (byte[] message in implementGeometry.Pack()) SendImplementToAog?.Invoke(message);
        }

        // Where the ISOBridge is, every 2 s: AgOpenGPS's own terminal goes on the bus through it, whether the TC runs or not
        public Action<System.Net.IPAddress> SendBridgeToAog;  // set by FormLoop: PGN 249
        private DateTime lastBridgeSentUtc = DateTime.MinValue;

        private void SendBridge()
        {
            if ((DateTime.UtcNow - lastBridgeSentUtc).TotalSeconds < 2) return;
            lastBridgeSentUtc = DateTime.UtcNow;
            if (cboxRadioAdapter.SelectedItem?.ToString() != UdpAdapterName) return;
            string ip = chkUdpAuto.Checked ? AutoIpProvider?.Invoke() : txtUdpIp.Text.Trim();
            if (System.Net.IPAddress.TryParse(ip, out System.Net.IPAddress bridge)) SendBridgeToAog?.Invoke(bridge);
        }

        private void NotifyStateChanged()
        {
            if (IsHandleCreated && InvokeRequired) BeginInvoke(new Action(NotifyStateChanged));
            else StateChanged?.Invoke();
        }

        // Clic sur la tuile : demarre / arrete (ou annule l'attente de l'IP)
        public void ToggleTaskController()
        {
            if (IsRunning || WaitingForIp)
            {
                Properties.Settings.Default.isobus_isOn = false;
                WaitingForIp = false;
                StopAogTaskControllerProcess();
                NotifyStateChanged();
            }
            else
            {
                StartAogTaskController();
            }
        }

        // Appele par FormLoop a chaque hello recu d'un module
        public void OnAutoIpAvailable()
        {
            if (WaitingForIp && !IsRunning) StartAogTaskController();
        }

        public FormISOBUS()
        {
            InitializeComponent();

            // Mode UDP ajoute a la fin de la liste : les index deja sauvegardes restent valides
            cboxRadioAdapter.Items.Add(UdpAdapterName);

            var f = new System.Drawing.Font("Tahoma", 18F, System.Drawing.FontStyle.Bold);
            txtUdpIp = new TextBox { Font = f, Width = 220, Text = Properties.Settings.Default.isobus_udpIp };
            chkUdpAuto = new CheckBox { Text = "Auto", Font = f, AutoSize = true,
                                        Checked = Properties.Settings.Default.isobus_udpAutoIp };
            txtUdpIp.ReadOnly = chkUdpAuto.Checked;
            txtUdpIp.TextChanged += (s, e) => Properties.Settings.Default.isobus_udpIp = txtUdpIp.Text.Trim();
            chkUdpAuto.CheckedChanged += (s, e) =>
            {
                Properties.Settings.Default.isobus_udpAutoIp = chkUdpAuto.Checked;
                txtUdpIp.ReadOnly = chkUdpAuto.Checked;
            };
            // Nouvelle rangee sous la barre du haut (IP / Auto / numero de TC)
            const int optionsHeight = 88;
            pnlTcOptions = new FlowLayoutPanel
            {
                Location = new System.Drawing.Point(12, flowLayoutPanel1.Bottom + 3),   // juste sous la barre du haut
                Size = new System.Drawing.Size(619, optionsHeight),
                WrapContents = true,
                Visible = false
            };
            Controls.Add(pnlTcOptions);
            pnlTcOptions.BringToFront();            // au premier plan, rien ne peut la masquer
            int logBottom = textBoxRcv.Bottom;      // le log descend sous la rangee, son bas ne bouge pas
            textBoxRcv.Top = pnlTcOptions.Bottom + 5;
            textBoxRcv.Height = logBottom - textBoxRcv.Top;

            pnlTcOptions.Controls.Add(txtUdpIp);
            pnlTcOptions.Controls.Add(chkUdpAuto);
            pnlTcOptions.SetFlowBreak(chkUdpAuto, true);

            // Numero de TC (AOG-TaskController modifie) : Automatique / Manuel + instance 0 a 7
            var lblTc = new Label { Text = "TC :", Font = f, AutoSize = true, Margin = new Padding(12, 6, 3, 0) };
            cboxTcMode = new ComboBox { Font = f, Width = 170, DropDownStyle = ComboBoxStyle.DropDownList };
            cboxTcMode.Items.AddRange(new object[] { "Automatique", "Manuel" });
            cboxTcInstance = new ComboBox { Font = f, Width = 70, DropDownStyle = ComboBoxStyle.DropDownList };
            for (int n = 0; n <= 7; n++) cboxTcInstance.Items.Add(n);

            // valeurs sauvegardees (avant d'attacher les evenements, pour ne rien reecrire)
            cboxTcMode.SelectedIndex = Properties.Settings.Default.isobus_tcNumberMode == 1 ? 1 : 0;
            cboxTcInstance.SelectedIndex = Math.Max(0, Math.Min(7, Properties.Settings.Default.isobus_tcInstance));
            cboxTcInstance.Enabled = cboxTcMode.SelectedIndex == 1;

            cboxTcMode.SelectedIndexChanged += (s, e) =>
            {
                Properties.Settings.Default.isobus_tcNumberMode = cboxTcMode.SelectedIndex;
                cboxTcInstance.Enabled = cboxTcMode.SelectedIndex == 1;
            };
            cboxTcInstance.SelectedIndexChanged += (s, e) =>
                Properties.Settings.Default.isobus_tcInstance = (int)cboxTcInstance.SelectedItem;

            pnlTcOptions.Controls.Add(lblTc);
            pnlTcOptions.Controls.Add(cboxTcMode);
            pnlTcOptions.Controls.Add(cboxTcInstance);

            // TECU virtuel : --tecu_enabled=true|false
            chkTecu = new CheckBox { Text = "TECU", Font = f, AutoSize = true, Margin = new Padding(12, 3, 3, 3),
                                     Checked = Properties.Settings.Default.isobus_tecuEnabled };
            chkTecu.CheckedChanged += (s, e) => Properties.Settings.Default.isobus_tecuEnabled = chkTecu.Checked;
            pnlTcOptions.Controls.Add(chkTecu);

            // Surveille le lien TC <-> PCB : le TC affiche "Failed to send TC Status message!" quand le PCB ne repond pas
            var linkTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            linkTimer.Tick += (s, e) =>
            {
                bool bad = IsRunning && (DateTime.UtcNow - lastSendFailUtc).TotalSeconds < 6;
                if (bad != linkBad) { linkBad = bad; StateChanged?.Invoke(); }
            };
            linkTimer.Start();

            var implementTimer = new System.Windows.Forms.Timer { Interval = 200 };
            implementTimer.Tick += (s, e) => { SendImplement(); SendBridge(); };
            implementTimer.Start();

            cboxRadioAdapter.SelectedIndex = Properties.Settings.Default.isobus_canAdapterIndex;
            cboxRadioChannel.SelectedIndex = Properties.Settings.Default.isobus_canChannelIndex;
        }

        private void btnOpenIsobus_Click(object sender, EventArgs e)
        {
            StartAogTaskController();
        }

        private void btnCloseIsobus_Click(object sender, EventArgs e)
        {
            Properties.Settings.Default.isobus_isOn = false;
            StopAogTaskControllerProcess();
        }

        public void StartAogTaskController()
        {
            textBoxRcv.Clear();
            try
            {
                string path = GetInstallationPath();
                if (string.IsNullOrEmpty(path))
                {
                    MessageBox.Show("AOG-TaskController is not installed??");
                    return;
                }

                // Stop any other running instances
                Process[] processes = Process.GetProcessesByName("AOG-TaskController");
                foreach (Process process in processes)
                {
                    process.Kill();
                }

                path += @"\bin\AOG-TaskController.exe";

                StoppedUnexpectedly = false;
                stopRequested = false;
                lastSendFailUtc = DateTime.MinValue;

                // Arguments du numero de TC : --tc_number_mode=auto|manual [--tc_function_instance=0..7]
                bool tcManual = cboxTcMode.SelectedIndex == 1;
                string tcArgs = " --tc_number_mode=" + (tcManual ? "manual" : "auto")
                              + (tcManual ? " --tc_function_instance=" + cboxTcInstance.SelectedItem : "")
                              + " --tecu_enabled=" + (chkTecu.Checked ? "true" : "false");

                bool udp = cboxRadioAdapter.SelectedItem.ToString() == UdpAdapterName;
                string arguments;
                if (udp)
                {
                    string ip = txtUdpIp.Text.Trim();
                    if (chkUdpAuto.Checked)
                    {
                        ip = AutoIpProvider?.Invoke();
                        if (string.IsNullOrEmpty(ip))
                        {
                            // Aucun module n'a encore repondu : on attend le premier hello
                            WaitingForIp = true;
                            Properties.Settings.Default.isobus_isOn = true;
                            AppendLog(">>> En attente de l'IP du PCB (aucun module n'a encore repondu)...");
                            NotifyStateChanged();
                            return;
                        }
                        txtUdpIp.Text = ip;
                    }
                    if (!System.Net.IPAddress.TryParse(ip, out _))
                    {
                        MessageBox.Show("Adresse IP invalide");
                        return;
                    }
                    arguments = $"--can_adapter={UdpAdapterName} --can_channel={ip}{tcArgs} --log_level=debug --log2file";
                }
                else
                {
                    arguments = $"--can_adapter={cboxRadioAdapter.SelectedItem} --can_channel={cboxRadioChannel.SelectedItem}{tcArgs} --log_level=debug  --log2file";
                }
                WaitingForIp = false;
                AppendLog(">>> AOG-TaskController.exe " + arguments);

                aogTaskControllerProcess = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = path,
                        Arguments = arguments,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    },
                    EnableRaisingEvents = true
                };

                aogTaskControllerProcess.OutputDataReceived += AogTaskControllerProcess_OutputDataReceived;
                aogTaskControllerProcess.ErrorDataReceived += AogTaskControllerProcess_OutputDataReceived;
                aogTaskControllerProcess.Exited += (_, __) =>
                {
                    StoppedUnexpectedly = !stopRequested;
                    UpdateComponentVisibility();
                    NotifyStateChanged();
                };
                // Before the TC: the implement says its distances as soon as a TC asks for them
                if (udp) StartImplementListener(txtUdpIp.Text.Trim()); else StopImplementListener();

                aogTaskControllerProcess.Start();
                aogTaskControllerProcess.BeginOutputReadLine();

                UpdateComponentVisibility();

                Properties.Settings.Default.isobus_isOn = true;
                NotifyStateChanged();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message);
            }
        }

        public void StopAogTaskControllerProcess()
        {
            try
            {
                stopRequested = true;
                StopImplementListener();
                if (aogTaskControllerProcess == null || aogTaskControllerProcess.HasExited)
                    return;

                aogTaskControllerProcess.CloseMainWindow();
                var startTime = DateTime.UtcNow;
                while (!aogTaskControllerProcess.HasExited)
                {
                    if ((DateTime.UtcNow - startTime).TotalSeconds > 5)
                    {
                        aogTaskControllerProcess.Kill(); // Force close if not exiting gracefully
                        break;
                    }
                    Application.DoEvents();
                }
                aogTaskControllerProcess.Close();
                aogTaskControllerProcess = null;
                AppendLog(">>> AOG-TaskController.exe stopped");
                UpdateComponentVisibility();
                NotifyStateChanged();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message);
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            UpdateComponentVisibility();
        }

        private void AogTaskControllerProcess_OutputDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                if (e.Data.Contains("Failed to send TC Status")) lastSendFailUtc = DateTime.UtcNow;
                AppendLog(e.Data);
            }
        }

        private const int MaxLogLength = 100000; // Limit to 100,000 characters
        private void AppendLog(string message)
        {
            if (InvokeRequired)
            {
                Invoke(new Action<string>(AppendLog), message);
            }
            else
            {
                textBoxRcv.AppendText(message + Environment.NewLine);

                // Trim log if it exceeds the maximum allowed length
                if (textBoxRcv.TextLength > MaxLogLength)
                {
                    // Remove oldest lines to keep memory usage low
                    int excess = textBoxRcv.TextLength - MaxLogLength;
                    textBoxRcv.Select(0, excess);
                    textBoxRcv.SelectedText = string.Empty;
                }
            }
        }

        private void btnIsobusOK_Click(object sender, EventArgs e)
        {
            Hide();
        }

        private void linkDownloadIsobus_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://www.github.com/GwnDaan/AOG-TaskController",
                    UseShellExecute = true // Required to open URLs in the browser
                });
            }
            catch (Exception ex)
            {
                // Handle exceptions (e.g., no default browser set)
                MessageBox.Show($"An error occurred: {ex.Message}");
            }
        }

        private static string GetInstallationPath()
        {
            string path = @"SOFTWARE\AOG-TaskController";

            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                using (RegistryKey key = baseKey.OpenSubKey(path))
                {
                    if (key != null)
                    {
                        return key.GetValue("").ToString();
                    }
                }
            }

            return null;
        }

        private void UpdateComponentVisibility()
        {
            if (InvokeRequired)
            {
                Invoke(new Action(UpdateComponentVisibility));
            }
            else
            {
                string path = GetInstallationPath();
                if (string.IsNullOrEmpty(path))
                {
                    flowLayoutDownloadIsobus.Visible = true;
                    flowLayoutCANAdapter.Visible = false;
                    btnOpenIsobus.Visible = false;
                    btnCloseIsobus.Visible = false;
                    cboxRadioAdapter.Enabled = false;
                    textBoxRcv.Visible = false;
                }
                else if (aogTaskControllerProcess == null || aogTaskControllerProcess.HasExited)
                {
                    flowLayoutDownloadIsobus.Visible = false;
                    flowLayoutCANAdapter.Visible = true;
                    btnOpenIsobus.Visible = true;
                    btnCloseIsobus.Visible = false;
                    cboxRadioAdapter.Enabled = true;
                    textBoxRcv.Visible = true;
                }
                else
                {
                    flowLayoutDownloadIsobus.Visible = false;
                    flowLayoutCANAdapter.Visible = true;
                    btnOpenIsobus.Visible = false;
                    btnCloseIsobus.Visible = true;
                    cboxRadioAdapter.Enabled = false;
                    textBoxRcv.Visible = true;
                }
                UpdateChannelSelection();
            }
        }

        private void cboxRadioAdapter_SelectedIndexChanged(object sender, EventArgs e)
        {
            UpdateChannelSelection();
            Properties.Settings.Default.isobus_canAdapterIndex = cboxRadioAdapter.SelectedIndex;
        }

        private void UpdateChannelSelection()
        {
            if (InvokeRequired)
            {
                Invoke(new Action(UpdateChannelSelection));
            }
            else
            {
                string path = GetInstallationPath();
                if (string.IsNullOrEmpty(path))
                {
                    flowLayoutChannel.Visible = false;
                    cboxRadioChannel.Enabled = false;
                    pnlTcOptions.Visible = false;
                }
                else
                {
                    pnlTcOptions.Visible = true;
                    // Check if current adapter allows channel selection
                    string adapter = cboxRadioAdapter.SelectedItem.ToString();

                    // Champs IP / Auto : visibles seulement en mode UDP
                    bool isUdp = adapter == UdpAdapterName;
                    bool idle = aogTaskControllerProcess == null || aogTaskControllerProcess.HasExited;
                    txtUdpIp.Visible = chkUdpAuto.Visible = isUdp;
                    txtUdpIp.Enabled = chkUdpAuto.Enabled = idle;
                    cboxTcMode.Enabled = idle;
                    chkTecu.Enabled = idle;
                    cboxTcInstance.Enabled = idle && cboxTcMode.SelectedIndex == 1;

                    Dictionary<string, int> adapterChannels = new Dictionary<string, int>
                    {
                        { "PEAK-PCAN", 16 },
                        { "InnoMaker-USB2CAN", 2 },
                        { "Rusoku-TouCAN", 16 },
                        { "SYS-TEC-USB2CAN", 2 }
                    };
                    if (adapterChannels.ContainsKey(adapter))
                    {
                        flowLayoutChannel.Visible = true;
                        cboxRadioChannel.Items.Clear();
                        for (int i = 1; i <= adapterChannels[adapter]; i++)
                        {
                            cboxRadioChannel.Items.Add(i);
                        }
                    }
                    else
                    {
                        flowLayoutChannel.Visible = false;
                    }

                    // Set the channel index to the known item, only if the adapter is the same
                    if (cboxRadioChannel.Items.Count > 0)   // vide en mode UDP
                    {
                        if (Properties.Settings.Default.isobus_canAdapterIndex == cboxRadioAdapter.SelectedIndex)
                        {
                            cboxRadioChannel.SelectedIndex = Properties.Settings.Default.isobus_canChannelIndex;
                        }
                        else
                        {
                            cboxRadioChannel.SelectedIndex = 0;
                        }
                    }

                    // Disable channel selection if the process is running
                    if (aogTaskControllerProcess == null || aogTaskControllerProcess.HasExited)
                    {
                        cboxRadioChannel.Enabled = true;
                    }
                    else
                    {
                        cboxRadioChannel.Enabled = false;
                    }
                }
            }
        }

        private void cboxRadioChannel_SelectedIndexChanged(object sender, EventArgs e)
        {
            Properties.Settings.Default.isobus_canChannelIndex = cboxRadioChannel.SelectedIndex;
        }
    }
}
