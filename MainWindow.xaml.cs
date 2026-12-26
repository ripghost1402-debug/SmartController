using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using LibreHardwareMonitor.Hardware;
using OpenRgbClient = OpenRGB.NET.OpenRgbClient;
using RgbColor = OpenRGB.NET.Color;

namespace SmartController
{
    public partial class MainWindow : Window
    {
        private readonly Computer computer;
        private readonly DispatcherTimer timer;
        private readonly UpdateVisitor visitor;

        private bool monitorReady = false;

        // Uma caixa (cartão) para cada ventoinha detectada.
        private sealed class FanCard
        {
            public Border Root = null!;
            public RotateTransform Rotation = null!;
            public TextBlock RpmText = null!;
            public TextBlock ExtraText = null!;
            public double Period;   // segundos por volta (0 = parada)
            public double MaxRpm;

            // Controle de velocidade
            public IControl Control = null!;
            public Slider SpeedSlider = null!;
            public TextBlock ModeText = null!;
            public bool Manual;     // true = velocidade definida pelo usuário
            public bool Updating;   // true = o programa está movendo o slider
            public bool IsGpu;      // ventoinha da placa de vídeo
            public bool Curve;      // true = controlada pela curva de temperatura
            public double LastApplied = -100;   // última % aplicada pela curva
            public double Rpm = -1;             // RPM lido (-1 = sem leitura)
            public double AppliedPercent;       // % que o programa mandou
            public int StallTicks;              // ciclos com a ventoinha parada
            public string Name = "";
        }

        private double hottest;     // maior temperatura (CPU/GPU) do ciclo
        private double cpuTemp;     // temperatura da CPU no ciclo (0 = sem leitura)
        private double gpuTemp;     // temperatura da GPU no ciclo (0 = sem leitura)
        private double ramLoad;     // uso de RAM no ciclo (%)
        private double fanRpm;      // RPM da primeira ventoinha ativa
        private double cpuLoad;     // uso da CPU no ciclo (%)
        private double gpuLoad;     // uso da GPU no ciclo (%)

        private enum FanMode { Auto, Silent, Normal, Turbo, Manual, Smart }

        private FanMode currentMode = FanMode.Auto;
        private DateTime lastAlertSound = DateTime.MinValue;

        // Limites (em °C). Altere aqui quando quiser ajustar.
        private const double AlertLimit = 80.0;     // mostra o alerta de temperatura alta

        // Curvas dos perfis: (temperatura em °C, velocidade em %).
        private static readonly Dictionary<FanMode, (double Temp, double Percent)[]>
            Profiles = new()
            {
                [FanMode.Silent] = new (double Temp, double Percent)[]
                    { (30, 30), (50, 35), (65, 50), (75, 70), (85, 100) },
                [FanMode.Normal] = new (double Temp, double Percent)[]
                    { (30, 35), (50, 45), (60, 60), (70, 80), (80, 100) },
                [FanMode.Turbo] = new (double Temp, double Percent)[]
                    { (30, 50), (45, 65), (55, 80), (65, 100) }
            };

        private readonly Dictionary<string, FanCard> fanCards = new();

        public MainWindow()
        {
            InitializeComponent();

            MasterSlider.ValueChanged += MasterSlider_ValueChanged;
            SetMode(FanMode.Auto);
            ShowPage("Home");
            HighlightStress();
            InitRgb();
            InitAi();
            LoadSettings();
            InitAdmin();
            InitTray();
            InitSettings();

            computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMotherboardEnabled = true,
                IsControllerEnabled = true,
                IsMemoryEnabled = true,
                IsStorageEnabled = true,
                IsNetworkEnabled = true
            };

            visitor = new UpdateVisitor();

            timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };

            timer.Tick += (_, _) => UpdateSensors();

            try
            {
                computer.Open();
                monitorReady = true;

                UpdateSensors();
                timer.Start();
            }
            catch (Exception ex)
            {
                SensorOutput.Text =
                    "Erro ao iniciar monitoramento:\n" +
                    ex.Message;
            }
        }

        // ---------- Botões ----------

        private void ShowPage(string page)
        {
            PageHome.Visibility = page == "Home"
                ? Visibility.Visible : Visibility.Collapsed;
            PageFans.Visibility = page == "Fans"
                ? Visibility.Visible : Visibility.Collapsed;
            PageSensors.Visibility = page == "Sensors"
                ? Visibility.Visible : Visibility.Collapsed;
            PageStress.Visibility = page == "Stress"
                ? Visibility.Visible : Visibility.Collapsed;
            PageRgb.Visibility = page == "Rgb"
                ? Visibility.Visible : Visibility.Collapsed;
            PageAi.Visibility = page == "Ai"
                ? Visibility.Visible : Visibility.Collapsed;
            PageSettings.Visibility = page == "Settings"
                ? Visibility.Visible : Visibility.Collapsed;

            var items = new[]
            {
                (Button: NavHomeButton, Name: "Home"),
                (Button: NavFansButton, Name: "Fans"),
                (Button: NavSensorsButton, Name: "Sensors"),
                (Button: NavStressButton, Name: "Stress"),
                (Button: NavRgbButton, Name: "Rgb"),
                (Button: NavAiButton, Name: "Ai"),
                (Button: NavSettingsButton, Name: "Settings")
            };

            foreach (var item in items)
            {
                if (item.Name == page)
                {
                    item.Button.Background = Hex("#1F1F1F");
                    item.Button.BorderBrush = Hex("#FF6A13");
                }
                else
                {
                    item.Button.ClearValue(Button.BackgroundProperty);
                    item.Button.ClearValue(Button.BorderBrushProperty);
                }
            }

            // Mostra os dados na hora, sem esperar o próximo ciclo.
            if (page == "Sensors" && monitorReady)
                UpdateSensors();
        }

        private void Nav_Click(object sender, RoutedEventArgs e)
        {
            ShowPage((sender as Button)?.Tag?.ToString() ?? "Home");
        }

        private void QuickAction_Click(object sender, RoutedEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag?.ToString() ?? "";

            switch (tag)
            {
                case "NavFans":
                    ShowPage("Fans");
                    break;

                case "NavSensors":
                    ShowPage("Sensors");
                    break;

                case "ModeSilent":
                    SetMode(FanMode.Silent);
                    ShowPage("Fans");
                    break;

                case "ModeTurbo":
                    SetMode(FanMode.Turbo);
                    ShowPage("Fans");
                    break;
            }
        }

        // Memória física real, direto do Windows (não depende do sensor).
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class MemoryStatusEx
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx lpBuffer);

        private void UpdateRam(
            List<(IHardware Hardware, ISensor Sensor)> samples)
        {
            ramLoad = 0;
            RamValue.Text = "-- %";
            RamDetail.Text = "Memória";

            var status = new MemoryStatusEx();

            if (!GlobalMemoryStatusEx(status) || status.ullTotalPhys == 0)
                return;

            const double gb = 1024.0 * 1024.0 * 1024.0;
            double total = status.ullTotalPhys / gb;
            double used = (status.ullTotalPhys - status.ullAvailPhys) / gb;

            ramLoad = status.dwMemoryLoad;
            RamValue.Text = $"{ramLoad:F0} %";
            RamDetail.Text = $"{used:F1} GB de {total:F1} GB";
        }

        // Atualiza medidores em arco, termômetro e nomes dos componentes.
        private void UpdateGauges(
            List<(IHardware Hardware, ISensor Sensor)> samples)
        {
            var cpu = samples
                .Select(x => x.Hardware)
                .FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);

            if (cpu != null)
                CpuName.Text = cpu.Name;

            var gpu = samples
                .Select(x => x.Hardware)
                .FirstOrDefault(h => IsGpu(h));

            if (gpu != null)
                GpuName.Text = gpu.Name;

            CpuGauge.Fraction = Math.Clamp(cpuTemp / 100.0, 0, 1);
            GpuGauge.Fraction = Math.Clamp(gpuTemp / 100.0, 0, 1);
            RamGauge.Fraction = Math.Clamp(ramLoad / 100.0, 0, 1);
            FanGauge.Fraction = Math.Clamp(fanRpm / 3000.0, 0, 1);

            // Termômetro geral: maior temperatura entre CPU e GPU.
            ThermoFill.Height = ThermoTrack.ActualHeight *
                Math.Clamp(hottest / 100.0, 0, 1);

            ThermoText.Text = hottest > 0 ? $"{hottest:F0} °C" : "-- °C";

            if (hottest <= 0)
            {
                HealthText.Text = "Sem leitura";
                HealthDot.Fill = Hex("#8A8A8A");
            }
            else if (hottest < 70)
            {
                HealthText.Text = "Bom";
                HealthDot.Fill = Hex("#4ADE80");
            }
            else if (hottest < AlertLimit)
            {
                HealthText.Text = "Atenção";
                HealthDot.Fill = Hex("#FBBF24");
            }
            else
            {
                HealthText.Text = "Alto";
                HealthDot.Fill = Hex("#E5484D");
            }
        }

        private void CopySensors_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(SensorOutput.Text);
        }

        // ---------- Funções auxiliares ----------

        private static SolidColorBrush Hex(string color)
        {
            return (SolidColorBrush)new BrushConverter()
                .ConvertFromString(color)!;
        }

        private static bool ValidValue(float? value)
        {
            return value.HasValue &&
                   !float.IsNaN(value.Value) &&
                   !float.IsInfinity(value.Value);
        }

        private static bool ValidTemperature(float? value)
        {
            return ValidValue(value) &&
                   value!.Value > 0 &&
                   value.Value < 115;
        }

        private static bool Has(string text, string search)
        {
            return text.Contains(
                search,
                StringComparison.OrdinalIgnoreCase);
        }

        private static string Format(float value)
        {
            return value.ToString(
                "F1",
                CultureInfo.CurrentCulture);
        }

        private static bool IsGpu(IHardware hardware)
        {
            return hardware.HardwareType == HardwareType.GpuAmd ||
                   hardware.HardwareType == HardwareType.GpuNvidia ||
                   hardware.HardwareType == HardwareType.GpuIntel;
        }

        private static int CpuPriority(ISensor sensor)
        {
            string name = sensor.Name;

            if (Has(name, "Tctl") || Has(name, "Tdie"))
                return 100;

            if (Has(name, "Package"))
                return 80;

            if (Has(name, "Core Average"))
                return 60;

            return 0;
        }

        private static int GpuPriority(ISensor sensor)
        {
            if (Has(sensor.Name, "Hot Spot"))
                return 20;

            if (Has(sensor.Name, "Core"))
                return 100;

            return 0;
        }

        // ---------- Atualização dos sensores ----------

        private void UpdateSensors()
        {
            if (!monitorReady)
                return;

            CpuTemperature.Text = "-- °C";
            CpuUsage.Text = "Uso: -- %";

            GpuTemperature.Text = "-- °C";
            GpuUsage.Text = "Uso: -- %";

            FanSpeed.Text = "-- RPM";
            hottest = 0;
            cpuTemp = 0;
            gpuTemp = 0;
            fanRpm = 0;
            cpuLoad = 0;
            gpuLoad = 0;

            var output = new StringBuilder();

            var samples = new List<
                (IHardware Hardware, ISensor Sensor)>();

            try
            {
                computer.Accept(visitor);
            }
            catch (Exception ex)
            {
                output.AppendLine(
                    "Erro na atualização geral: " +
                    ex.Message);
            }

            foreach (var hardware in computer.Hardware)
            {
                ReadHardware(
                    hardware,
                    output,
                    samples);
            }

            UpdateCpu(samples, output);
            UpdateGpu(samples);
            UpdateFans(samples, output);
            UpdateAi();
            ApplyThermalSafety();
            ApplyCurves();
            ApplySmartFans();
            UpdateAlert();
            UpdateSmartAlerts();
            UpdateRam(samples);
            UpdateGauges(samples);
            TrackSensorRanges(samples);
            UpdateSensorView(samples);
            UpdateStress();
            UpdateTray();
            UpdateRgbStatus();

            SensorOutput.Text = output.Length > 0
                ? output.ToString()
                : "Nenhum sensor encontrado.";
        }

        private void ReadHardware(
            IHardware hardware,
            StringBuilder output,
            List<(IHardware Hardware, ISensor Sensor)> samples)
        {
            output.AppendLine();
            output.AppendLine(
                $"HARDWARE: {hardware.Name}");

            output.AppendLine(
                $"TIPO: {hardware.HardwareType}");

            output.AppendLine(
                $"SENSORES: {hardware.Sensors.Length}");

            output.AppendLine(
                $"SUBDISPOSITIVOS: {hardware.SubHardware.Length}");

            foreach (var sensor in hardware.Sensors)
            {
                samples.Add((hardware, sensor));

                string value = sensor.Value.HasValue
                    ? Format(sensor.Value.Value)
                    : "INDISPONÍVEL";

                output.AppendLine(
                    $"{sensor.Name}: {value} " +
                    $"({sensor.SensorType}) | " +
                    $"ID: {sensor.Identifier}");
            }

            foreach (var child in hardware.SubHardware)
            {
                ReadHardware(
                    child,
                    output,
                    samples);
            }
        }

        private void UpdateCpu(
            List<(IHardware Hardware, ISensor Sensor)> samples,
            StringBuilder output)
        {
            var cpuSensors = samples
                .Where(x =>
                    x.Hardware.HardwareType ==
                    HardwareType.Cpu)
                .Select(x => x.Sensor)
                .ToList();

            // Aceita qualquer temperatura válida; a prioridade só ordena.
            var temperature = cpuSensors
                .Where(s =>
                    s.SensorType == SensorType.Temperature &&
                    ValidTemperature(s.Value))
                .OrderByDescending(CpuPriority)
                .ThenByDescending(s => s.Value)
                .FirstOrDefault();

            if (temperature != null)
            {
                CpuTemperature.Text =
                    $"{Format(temperature.Value!.Value)} °C";
                hottest = Math.Max(hottest, temperature.Value.Value);
                cpuTemp = temperature.Value.Value;
            }
            else
            {
                output.AppendLine();
                output.AppendLine(
                    "AVISO: Temperatura da CPU indisponível.");

                var cpuTemps = cpuSensors.Where(
                    s => s.SensorType ==
                         SensorType.Temperature);

                foreach (var sensor in cpuTemps)
                {
                    output.AppendLine(
                        $"CPU TEMP: {sensor.Name} = " +
                        $"{sensor.Value?.ToString() ?? "SEM LEITURA"}");
                }
            }

            var load = cpuSensors.FirstOrDefault(s =>
                s.SensorType == SensorType.Load &&
                Has(s.Name, "Total") &&
                ValidValue(s.Value));

            if (load != null)
            {
                CpuUsage.Text =
                    $"Uso: {Format(load.Value!.Value)} %";
                cpuLoad = load.Value.Value;
            }
        }

        private void UpdateGpu(
            List<(IHardware Hardware, ISensor Sensor)> samples)
        {
            var gpuSensors = samples
                .Where(x => IsGpu(x.Hardware))
                .Select(x => x.Sensor)
                .ToList();

            var temperature = gpuSensors
                .Where(s =>
                    s.SensorType == SensorType.Temperature &&
                    ValidTemperature(s.Value))
                .OrderByDescending(GpuPriority)
                .ThenByDescending(s => s.Value)
                .FirstOrDefault();

            if (temperature != null)
            {
                GpuTemperature.Text =
                    $"{Format(temperature.Value!.Value)} °C";
                hottest = Math.Max(hottest, temperature.Value.Value);
                gpuTemp = temperature.Value.Value;
            }

            var load = gpuSensors.FirstOrDefault(s =>
                s.SensorType == SensorType.Load &&
                (Has(s.Name, "Core") ||
                 Has(s.Name, "GPU Total")) &&
                ValidValue(s.Value));

            if (load != null)
            {
                GpuUsage.Text =
                    $"Uso: {Format(load.Value!.Value)} %";
                gpuLoad = load.Value.Value;
            }
        }

        private void UpdateFans(
            List<(IHardware Hardware, ISensor Sensor)> samples,
            StringBuilder output)
        {
            output.AppendLine();
            output.AppendLine("=== VENTOINHAS ===");

            var fans = samples
                .Where(x =>
                    x.Sensor.SensorType == SensorType.Fan &&
                    ValidValue(x.Sensor.Value) &&
                    x.Sensor.Value!.Value >= 0)
                .ToList();

            if (fans.Count == 0)
            {
                output.AppendLine(
                    "Nenhuma ventoinha com leitura RPM disponível.");
            }
            else
            {
                var active = fans.FirstOrDefault(x =>
                    x.Sensor.Value!.Value > 0);

                if (active.Sensor != null)
                {
                    FanSpeed.Text =
                        $"{active.Sensor.Value!.Value:F0} RPM";
                    fanRpm = active.Sensor.Value!.Value;
                }
                else
                {
                    FanSpeed.Text = "0 RPM";
                }

                foreach (var fan in fans)
                {
                    output.AppendLine(
                        $"{fan.Hardware.Name} / " +
                        $"{fan.Sensor.Name}: " +
                        $"{fan.Sensor.Value!.Value:F0} RPM");
                }
            }

            UpdateFanCards(fans, samples, output);

            output.AppendLine();
            output.AppendLine("=== CONTROLES DE FAN ===");

            var controls = samples.Where(x =>
                x.Sensor.SensorType == SensorType.Control &&
                ValidValue(x.Sensor.Value));

            foreach (var control in controls)
            {
                output.AppendLine(
                    $"{control.Hardware.Name} / " +
                    $"{control.Sensor.Name}: " +
                    $"{Format(control.Sensor.Value!.Value)} %");
            }
        }

        // ---------- Caixas animadas das ventoinhas ----------

        private const double ThermalLimit = 85.0;   // °C: acima disso volta ao automático
        private const double MinFanPercent = 20.0;  // mínimo permitido no modo manual

        // O sensor de controle de uma ventoinha tem o mesmo identificador,
        // trocando "/fan/" por "/control/".
        private static string ControlIdFor(ISensor fan)
        {
            return fan.Identifier.ToString().Replace("/fan/", "/control/");
        }

        private void UpdateFanCards(
            List<(IHardware Hardware, ISensor Sensor)> fans,
            List<(IHardware Hardware, ISensor Sensor)> samples,
            StringBuilder output)
        {
            var controls = samples
                .Where(x => x.Sensor.SensorType == SensorType.Control)
                .ToList();

            var entries =
                new List<(IHardware Hardware, ISensor Fan, ISensor Control)>();

            // Ventoinhas com leitura de RPM (placa-mãe e GPU)
            foreach (var fan in fans)
            {
                string controlId = ControlIdFor(fan.Sensor);

                var control = controls.FirstOrDefault(c =>
                    c.Sensor.Identifier.ToString() == controlId);

                // Plano B: mesmo hardware e mesmo nome.
                if (control.Sensor == null)
                {
                    control = controls.FirstOrDefault(c =>
                        c.Hardware == fan.Hardware &&
                        c.Sensor.Name == fan.Sensor.Name);
                }

                entries.Add((fan.Hardware, fan.Sensor, control.Sensor));
            }

            // Ventoinhas de GPU que só têm controle (%), sem leitura de RPM
            foreach (var c in controls.Where(x =>
                IsGpu(x.Hardware) && ValidValue(x.Sensor.Value)))
            {
                string id = c.Sensor.Identifier.ToString();
                bool hasFan = entries.Any(en => en.Control != null && en.Control.Identifier.ToString() == id);

                if (!hasFan)
                    entries.Add((c.Hardware, null!, c.Sensor));
            }

            output.AppendLine();
            output.AppendLine("=== VÍNCULO VENTOINHA / CONTROLE ===");

            foreach (var en in entries)
            {
                string fanName = en.Fan != null ? en.Fan.Name : "(sem RPM)";

                string ctl = en.Control != null
                    ? $"{en.Control.Identifier} | modo: {en.Control.Control?.ControlMode}"
                    : "SEM CONTROLE";

                output.AppendLine($"{en.Hardware.Name} / {fanName} -> {ctl}");
            }

            foreach (var entry in entries)
            {
                ISensor main = entry.Fan ?? entry.Control;
                string id = main.Identifier.ToString();

                if (!fanCards.TryGetValue(id, out var card))
                {
                    card = CreateFanCard(entry.Hardware, main.Name, entry.Control);
                    fanCards[id] = card;
                    FanPanel.Children.Add(card.Root);
                }

                float? rpm = entry.Fan?.Value;
                float? percent = entry.Control?.Value;

                UpdateFanCard(card, rpm, percent);
            }

            NoFansText.Visibility = fanCards.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private FanCard CreateFanCard(
            IHardware hardware,
            string name,
            ISensor controlSensor)
        {
            var amber = Hex("#FF6A13");
            var idleBorder = Hex("#2E2E2E");

            var card = new FanCard();
            card.Control = controlSensor?.Control!;
            card.IsGpu = IsGpu(hardware);
            card.Name = name;

            var rotation = new RotateTransform(0, 50, 50);

            // Desenho da hélice: 4 pás + centro, em um quadro de 100x100.
            var blades = new Canvas
            {
                Width = 100,
                Height = 100,
                RenderTransform = rotation
            };

            for (int i = 0; i < 4; i++)
            {
                blades.Children.Add(new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(
                        "M50,50 C32,36 34,6 50,6 C66,6 68,36 50,50 Z"),
                    Fill = amber,
                    Opacity = 0.9,
                    RenderTransform = new RotateTransform(i * 90, 50, 50)
                });
            }

            var hub = new Ellipse
            {
                Width = 20,
                Height = 20,
                Fill = Hex("#141414"),
                Stroke = amber,
                StrokeThickness = 2
            };
            Canvas.SetLeft(hub, 40);
            Canvas.SetTop(hub, 40);
            blades.Children.Add(hub);

            var icon = new Viewbox
            {
                Width = 90,
                Height = 90,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = blades
            };

            var tagText = new TextBlock
            {
                Text = IsGpu(hardware) ? "GPU" : "Sistema",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = amber,
                Margin = new Thickness(0, 0, 0, 6)
            };

            var rpmText = new TextBlock
            {
                Text = "-- RPM",
                FontSize = 26,
                FontWeight = FontWeights.SemiBold,
                Foreground = Hex("#F2F2F2"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 2)
            };

            var nameText = new TextBlock
            {
                Text = name,
                FontSize = 13,
                Foreground = Hex("#8A8A8A"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var extraText = new TextBlock
            {
                FontSize = 12,
                Foreground = Hex("#D0D0D0"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
                Visibility = Visibility.Collapsed
            };

            // Parte de cima da caixa: clicar mostra/oculta o texto extra.
            var info = new StackPanel
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand
            };
            info.Children.Add(tagText);
            info.Children.Add(icon);
            info.Children.Add(rpmText);
            info.Children.Add(nameText);
            info.Children.Add(extraText);

            info.MouseLeftButtonUp += (_, _) =>
            {
                extraText.Visibility =
                    extraText.Visibility == Visibility.Visible
                        ? Visibility.Collapsed
                        : Visibility.Visible;
            };

            // Parte de baixo: controle de velocidade.
            var controlPanel = new StackPanel
            {
                Margin = new Thickness(0, 12, 0, 0)
            };

            var modeText = new TextBlock
            {
                Text = card.Control != null
                    ? "Automático"
                    : "Sem controle de velocidade",
                FontSize = 12,
                Foreground = Hex("#8A8A8A"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };

            Slider slider = null!;

            if (card.Control != null)
            {
                double min = Math.Max(
                    MinFanPercent,
                    Math.Ceiling(card.Control.MinSoftwareValue));

                double max = Math.Min(
                    100,
                    Math.Floor(card.Control.MaxSoftwareValue));

                if (max <= min)
                    max = 100;

                slider = new Slider
                {
                    Minimum = min,
                    Maximum = max,
                    Value = min,
                    TickFrequency = 1,
                    IsSnapToTickEnabled = true,
                    ToolTip = "Arraste para definir a velocidade (%)"
                };

                slider.ValueChanged += (_, e) =>
                {
                    if (card.Updating)
                        return;

                    ApplyManual(card, (float)Math.Round(e.NewValue));
                };

                var autoButton = new Button
                {
                    Content = "Seguir modo geral",
                    Style = (Style)FindResource("BiosButton"),
                    Padding = new Thickness(8, 4, 8, 4),
                    FontSize = 12,
                    Margin = new Thickness(0, 8, 0, 0)
                };

                autoButton.Click += (_, _) => ApplyAuto(card);

                controlPanel.Children.Add(slider);
                controlPanel.Children.Add(modeText);
                controlPanel.Children.Add(autoButton);
            }
            else
            {
                controlPanel.Children.Add(modeText);
            }

            var content = new StackPanel();
            content.Children.Add(info);
            content.Children.Add(new Border
            {
                Height = 1,
                Background = idleBorder,
                Margin = new Thickness(0, 12, 0, 0)
            });
            content.Children.Add(controlPanel);

            var root = new Border
            {
                Width = 190,
                Margin = new Thickness(0, 0, 14, 14),
                Padding = new Thickness(16),
                CornerRadius = new CornerRadius(16),
                Background = Hex("#141414"),
                BorderBrush = idleBorder,
                BorderThickness = new Thickness(1),
                ToolTip = $"{hardware.Name}\n{name}",
                Child = content
            };

            root.MouseEnter += (_, _) => root.BorderBrush = amber;
            root.MouseLeave += (_, _) => root.BorderBrush = idleBorder;

            card.Root = root;
            card.Rotation = rotation;
            card.RpmText = rpmText;
            card.ExtraText = extraText;
            card.ModeText = modeText;
            card.SpeedSlider = slider;

            return card;
        }

        private static void ApplyManual(FanCard card, float percent)
        {
            if (card.Control == null)
                return;

            try
            {
                card.Control.SetSoftware(percent);
                card.Manual = true;
                card.Curve = false;
                card.AppliedPercent = percent;
                card.ModeText.Text = $"Manual: {percent:F0} %";
                card.ModeText.ToolTip = null;
            }
            catch (Exception ex)
            {
                card.ModeText.Text = "Falha ao controlar";
                card.ModeText.ToolTip = ex.Message;
            }
        }

        private static void ApplyAuto(FanCard card)
        {
            if (card.Control != null)
            {
                try
                {
                    card.Control.SetDefault();
                }
                catch (Exception)
                {
                    // ignora: o programa está só devolvendo o controle
                }

                card.ModeText.Text = "Automático";
                card.ModeText.ToolTip = null;
            }

            card.Manual = false;
            card.Curve = false;
            card.LastApplied = -100;
            card.AppliedPercent = 0;
        }

        private static void ApplyCurvePercent(FanCard card, float percent, string label = "Curva")
        {
            try
            {
                card.Control.SetSoftware(percent);
                card.Curve = true;
                card.LastApplied = percent;
                card.AppliedPercent = percent;
                card.ModeText.Text = $"{label}: {percent:F0} %";
                card.ModeText.ToolTip = null;
            }
            catch (Exception ex)
            {
                card.ModeText.Text = "Falha ao controlar";
                card.ModeText.ToolTip = ex.Message;
            }
        }

        // Se a CPU ou a GPU passar do limite, devolve ao automático
        // as ventoinhas que o usuário deixou em modo manual.
        private void ApplyThermalSafety()
        {
            if (hottest < ThermalLimit)
                return;

            bool changed = false;

            foreach (var card in fanCards.Values)
            {
                if (!card.Manual)
                    continue;

                ApplyAuto(card);
                card.ModeText.Text = "Automático (proteção térmica)";
                changed = true;
            }

            if (changed && currentMode == FanMode.Manual)
            {
                currentMode = FanMode.Auto;
                HighlightMode();
                ModeInfo.Text =
                    "Proteção térmica: as ventoinhas voltaram ao automático.";
            }
        }

        // Interpolação linear entre os pontos da curva.
        private static double CurvePercent(
            (double Temp, double Percent)[] curve,
            double temp)
        {
            if (temp <= curve[0].Temp)
                return curve[0].Percent;

            for (int i = 1; i < curve.Length; i++)
            {
                if (temp <= curve[i].Temp)
                {
                    var a = curve[i - 1];
                    var b = curve[i];
                    double t = (temp - a.Temp) / (b.Temp - a.Temp);
                    return a.Percent + t * (b.Percent - a.Percent);
                }
            }

            return curve[curve.Length - 1].Percent;
        }

        // Nos perfis Silencioso/Normal/Turbo, ajusta cada ventoinha
        // conforme a temperatura.
        private void ApplyCurves()
        {
            if (!Profiles.TryGetValue(currentMode, out var curve))
                return;

            foreach (var card in fanCards.Values)
            {
                // Ventoinha sem controle ou ajustada à mão: não mexe.
                if (card.Control == null || card.Manual)
                    continue;

                // GPU segue a temperatura da GPU; as demais, a maior.
                double temp = card.IsGpu && gpuTemp > 0
                    ? gpuTemp
                    : Math.Max(cpuTemp, gpuTemp);

                // Sem leitura de temperatura: deixa a placa decidir.
                if (temp <= 0)
                {
                    if (card.Curve)
                        ApplyAuto(card);

                    continue;
                }

                double target = Math.Round(CurvePercent(curve, temp));
                target = Math.Clamp(target, MinFanPercent, 100);

                // Evita ficar mudando por diferenças pequenas.
                if (card.Curve &&
                    Math.Abs(target - card.LastApplied) < 3 &&
                    target < 100)
                    continue;

                ApplyCurvePercent(card, (float)target);
            }
        }

        private void ApplyMasterToAll()
        {
            float percent = (float)Math.Round(MasterSlider.Value);

            foreach (var card in fanCards.Values)
                ApplyManual(card, percent);
        }

        private void SetMode(FanMode mode)
        {
            currentMode = mode;
            HighlightMode();

            ModeInfo.Text = mode switch
            {
                FanMode.Auto =>
                    "Automático: a placa-mãe e a GPU controlam as ventoinhas.",
                FanMode.Silent =>
                    "Silencioso: ventoinhas mais lentas, subindo com a temperatura.",
                FanMode.Normal =>
                    "Normal: equilíbrio entre ruído e temperatura.",
                FanMode.Turbo =>
                    "Turbo: ventoinhas rápidas para manter tudo frio.",
                FanMode.Manual =>
                    "Manual: todas na velocidade do controle ao lado. Dá para ajustar cada uma também.",
                FanMode.Smart =>
                    "IA: ajusta as ventoinhas sozinha, antecipando o aquecimento e evitando mudanças bruscas de barulho.",
                _ => ""
            };

            switch (mode)
            {
                case FanMode.Manual:
                    ApplyMasterToAll();
                    break;

                default:
                    // Auto ou perfil: solta qualquer ajuste manual.
                    // Nos perfis, a curva assume no mesmo instante.
                    foreach (var card in fanCards.Values)
                        ApplyAuto(card);

                    ApplyCurves();
                    ApplySmartFans();
                    break;
            }
        }

        private void HighlightMode()
        {
            var buttons = new[]
            {
                (Button: ModeAutoButton, Mode: FanMode.Auto),
                (Button: ModeSilentButton, Mode: FanMode.Silent),
                (Button: ModeNormalButton, Mode: FanMode.Normal),
                (Button: ModeTurboButton, Mode: FanMode.Turbo),
                (Button: ModeSmartButton, Mode: FanMode.Smart),
                (Button: ModeManualButton, Mode: FanMode.Manual)
            };

            foreach (var item in buttons)
            {
                if (item.Mode == currentMode)
                {
                    item.Button.Background = Hex("#FF6A13");
                    item.Button.Foreground = Hex("#0A0A0A");
                    SidebarMode.Text = item.Button.Content?.ToString() ?? "";
                }
                else
                {
                    item.Button.ClearValue(Button.BackgroundProperty);
                    item.Button.ClearValue(Button.ForegroundProperty);
                }
            }

            HighlightAi();
        }

        private void ModeButton_Click(object sender, RoutedEventArgs e)
        {
            string tag = (sender as Button)?.Tag?.ToString() ?? "";

            if (Enum.TryParse(tag, out FanMode mode))
                SetMode(mode);
        }

        private void MasterSlider_ValueChanged(
            object sender,
            RoutedPropertyChangedEventArgs<double> e)
        {
            MasterText.Text = $"Todas: {Math.Round(e.NewValue):F0} %";

            // Mexer no controle geral coloca tudo em modo manual.
            if (currentMode != FanMode.Manual)
                SetMode(FanMode.Manual);
            else
                ApplyMasterToAll();
        }

        // ---------- Alerta de superaquecimento ----------

        private bool alertEnabled = true;
        private bool alertToast = true;
        private volatile bool alertRgb = true;
        private volatile bool alertActive;
        private bool alertTest;
        private string alertCustomText = "";
        private double alertLimit = 85.0;               // °C
        private DateTime alertSnoozeUntil = DateTime.MinValue;

        private string HeatText()
        {
            var parts = new List<string>();

            if (cpuTemp >= alertLimit)
                parts.Add($"CPU {cpuTemp:F0} °C");

            if (gpuTemp >= alertLimit)
                parts.Add($"GPU {gpuTemp:F0} °C");

            if (parts.Count == 0)
                parts.Add($"{hottest:F0} °C");

            return string.Join(" e ", parts);
        }

        private string AlertMessage(string text)
        {
            if (!alertRgb)
                return text;

            return rgbConnected
                ? text + "  ·  RGB piscando em vermelho"
                : text + "  ·  RGB indisponível (OpenRGB desconectado)";
        }

        // Notificação de prioridade alta na central de notificações do Windows.
        private static void ShowWindowsToast(string title, string message)
        {
            try
            {
                new Microsoft.Toolkit.Uwp.Notifications.ToastContentBuilder()
                    .SetToastScenario(
                        Microsoft.Toolkit.Uwp.Notifications.ToastScenario.Reminder)
                    .AddText(title)
                    .AddText(message)
                    .Show(toast =>
                    {
                        toast.Priority =
                            global::Windows.UI.Notifications.ToastNotificationPriority.High;
                    });
            }
            catch (Exception)
            {
                // sem suporte a notificações: o aviso no programa continua
            }
        }

        private void StartAlert(string message, bool test, bool custom = false)
        {
            alertTest = test;
            alertCustomText = custom ? message : "";
            alertActive = true;
            lastAlertSound = DateTime.Now;
            System.Media.SystemSounds.Hand.Play();

            // As luzes piscam pela conexão com o OpenRGB.
            if (alertRgb && !rgbConnected)
                ConnectRgb();

            AlertText.Text = test ? message : AlertMessage(message);
            AlertBanner.Visibility = Visibility.Visible;

            if (alertToast)
                ShowWindowsToast(custom ? "Alerta da IA" : "Superaquecimento detectado!", message);
        }

        private void StopAlert()
        {
            alertActive = false;
            AlertBanner.Visibility = Visibility.Collapsed;

            // Não alerta de novo por 5 minutos, a menos que esfrie e esquente outra vez.
            alertSnoozeUntil = DateTime.Now.AddMinutes(5);

            try
            {
                Microsoft.Toolkit.Uwp.Notifications.ToastNotificationManagerCompat
                    .History.Clear();
            }
            catch (Exception)
            {
                // ignora
            }
        }

        private void StopAlert_Click(object sender, RoutedEventArgs e)
        {
            StopAlert();
        }

        private void AlertTest_Click(object sender, RoutedEventArgs e)
        {
            if (alertActive)
                return;

            StartAlert(
                "Teste de alerta. Aperte Parar alerta para encerrar.",
                true);
        }

        private void AlertOption_Click(object sender, RoutedEventArgs e)
        {
            switch ((sender as Button)?.Tag?.ToString())
            {
                case "Enabled": alertEnabled = !alertEnabled; break;
                case "Toast": alertToast = !alertToast; break;
                case "Rgb": alertRgb = !alertRgb; break;
            }

            HighlightAlert();
        }

        private void AlertLimitSlider_Changed(
            object sender,
            RoutedPropertyChangedEventArgs<double> e)
        {
            alertLimit = Math.Round(e.NewValue);
            AlertLimitText.Text = $"{alertLimit:F0} °C";
        }

        private void HighlightAlert()
        {
            SetSelected(AlertEnabledButton, alertEnabled);
            SetSelected(AlertToastButton, alertToast);
            SetSelected(AlertRgbButton, alertRgb);
        }

        // Chamado a cada ciclo: dispara o alerta e mantém até o usuário parar.
        private void UpdateAlert()
        {
            // Esfriou bem abaixo do limite: o próximo superaquecimento alerta na hora.
            if (hottest > 0 && hottest < alertLimit - 5)
                alertSnoozeUntil = DateTime.MinValue;

            if (!alertActive)
            {
                if (alertEnabled &&
                    hottest >= alertLimit &&
                    DateTime.Now >= alertSnoozeUntil)
                {
                    StartAlert("Superaquecimento: " + HeatText(), false);
                }

                return;
            }

            if (!alertTest)
            {
                string text = alertCustomText.Length > 0
                    ? alertCustomText
                    : "Superaquecimento: " + HeatText();

                AlertText.Text = AlertMessage(text);
            }

            if (DateTime.Now - lastAlertSound > TimeSpan.FromSeconds(30))
            {
                System.Media.SystemSounds.Hand.Play();
                lastAlertSound = DateTime.Now;
            }
        }

        private static void UpdateFanCard(
            FanCard card,
            float? rpm,
            float? percent)
        {
            bool hasRpm = ValidValue(rpm);
            bool hasPercent = ValidValue(percent);
            card.Rpm = hasRpm ? rpm!.Value : -1;

            if (hasRpm)
            {
                card.RpmText.Text = $"{rpm!.Value:F0} RPM";

                if (rpm.Value > card.MaxRpm)
                    card.MaxRpm = rpm.Value;

                card.ExtraText.Text = $"Máx. visto: {card.MaxRpm:F0} RPM";
            }
            else if (hasPercent)
            {
                card.RpmText.Text = $"{percent!.Value:F0} %";
                card.ExtraText.Text = "Esta ventoinha não informa RPM.";
            }
            else
            {
                card.RpmText.Text = "-- RPM";
            }

            // No modo automático, o slider acompanha o valor real.
            if (card.SpeedSlider != null && !card.Manual && hasPercent)
            {
                card.Updating = true;
                card.SpeedSlider.Value = Math.Clamp(
                    percent!.Value,
                    card.SpeedSlider.Minimum,
                    card.SpeedSlider.Maximum);
                card.Updating = false;
            }

            // Velocidade visual: RPM, ou % convertido para algo parecido.
            double visual = hasRpm
                ? rpm!.Value
                : hasPercent ? percent!.Value * 30.0 : 0;

            // Segundos por volta na tela (limitado para ficar legível).
            double period = visual > 0
                ? Math.Clamp(3000.0 / visual, 0.4, 6.0)
                : 0;

            // Só reinicia a animação se a velocidade mudou de verdade.
            if (Math.Abs(period - card.Period) <=
                0.08 * Math.Max(period, card.Period))
                return;

            card.Period = period;

            double current = card.Rotation.Angle % 360;
            card.Rotation.BeginAnimation(RotateTransform.AngleProperty, null);
            card.Rotation.Angle = current;

            if (period <= 0)
                return;

            var animation = new DoubleAnimation
            {
                From = current,
                To = current + 360,
                Duration = TimeSpan.FromSeconds(period),
                RepeatBehavior = RepeatBehavior.Forever
            };

            card.Rotation.BeginAnimation(
                RotateTransform.AngleProperty,
                animation);
        }

        // ---------- Iluminação RGB (via OpenRGB) ----------

        private enum RgbEffect { Static, Breathing, Rainbow, Blink, Heat, Off, Smart }

        private OpenRgbClient rgbClient = null!;
        private Thread? rgbThread;
        private CancellationTokenSource rgbCts = new();
        private readonly object rgbLock = new();
        private readonly List<(string Name, int Leds)> rgbDevices = new();
        private readonly HashSet<int> rgbSelected = new();
        private volatile bool rgbConnected;

        private volatile int rgbEffectId = (int)RgbEffect.Static;
        private volatile int rgbR = 255;
        private volatile int rgbG = 106;
        private volatile int rgbB = 19;
        private volatile int rgbBrightness = 100;
        private volatile int rgbSpeed = 5;

        private static readonly (string Name, string Hex)[] RgbSwatchList =
        {
            ("Laranja", "#FF6A13"), ("Vermelho", "#FF0000"), ("Verde", "#00FF40"),
            ("Azul", "#0040FF"), ("Ciano", "#00E5FF"), ("Roxo", "#8A2BE2"),
            ("Rosa", "#FF2D95"), ("Amarelo", "#FFD400"), ("Branco", "#FFFFFF")
        };

        private void InitRgb()
        {
            RgbRedSlider.ValueChanged += RgbSlider_Changed;
            RgbGreenSlider.ValueChanged += RgbSlider_Changed;
            RgbBlueSlider.ValueChanged += RgbSlider_Changed;
            RgbBrightnessSlider.ValueChanged += RgbSlider_Changed;
            RgbSpeedSlider.ValueChanged += RgbSlider_Changed;
            AlertLimitSlider.ValueChanged += AlertLimitSlider_Changed;

            RgbRing.HueChanged += OnRingHue;
            RgbToneSlider.ValueChanged += RgbToneSlider_Changed;

            BuildSwatches();
            HighlightRgbTab();

            HighlightRgb();
            HighlightAlert();

            // Tenta conectar ao abrir o programa (o alerta usa essa conexão).
            Loaded += (_, _) => EnsureRgbStarted();
        }

        private void HighlightRgb()
        {
            int e = rgbEffectId;

            SetSelected(RgbEffStatic, e == (int)RgbEffect.Static);
            SetSelected(RgbEffBreathing, e == (int)RgbEffect.Breathing);
            SetSelected(RgbEffRainbow, e == (int)RgbEffect.Rainbow);
            SetSelected(RgbEffBlink, e == (int)RgbEffect.Blink);
            SetSelected(RgbEffHeat, e == (int)RgbEffect.Heat);
            SetSelected(RgbEffOff, e == (int)RgbEffect.Off);
            SetSelected(RgbEffSmart, e == (int)RgbEffect.Smart);

            HighlightAi();
        }

        private void SetRgbEffect(RgbEffect effect)
        {
            rgbEffectId = (int)effect;
            HighlightRgb();
        }

        private void RgbEffect_Click(object sender, RoutedEventArgs e)
        {
            if (Enum.TryParse((sender as Button)?.Tag?.ToString(), out RgbEffect effect))
                SetRgbEffect(effect);
        }

        private void RgbSlider_Changed(
            object sender,
            RoutedPropertyChangedEventArgs<double> e)
        {
            rgbR = (int)RgbRedSlider.Value;
            rgbG = (int)RgbGreenSlider.Value;
            rgbB = (int)RgbBlueSlider.Value;
            rgbBrightness = (int)RgbBrightnessSlider.Value;
            rgbSpeed = (int)RgbSpeedSlider.Value;

            RgbRedText.Text = rgbR.ToString();
            RgbGreenText.Text = rgbG.ToString();
            RgbBlueText.Text = rgbB.ToString();
            RgbBrightnessText.Text = $"{rgbBrightness} %";
            RgbSpeedText.Text = rgbSpeed.ToString();

            RgbPreview.Background = new SolidColorBrush(
                Color.FromRgb((byte)rgbR, (byte)rgbG, (byte)rgbB));

            RgbHexText.Text = $"#{rgbR:X2}{rgbG:X2}{rgbB:X2}";

            double luminance = 0.299 * rgbR + 0.587 * rgbG + 0.114 * rgbB;
            RgbHexText.Foreground = Hex(luminance > 150 ? "#0A0A0A" : "#F2F2F2");

            if (!rgbSyncing)
                SyncRingFromRgb();

            // Mexer na cor volta para cor fixa se o efeito não usa a cor.
            bool colorSlider =
                sender == RgbRedSlider ||
                sender == RgbGreenSlider ||
                sender == RgbBlueSlider;

            int effect = rgbEffectId;

            if (colorSlider &&
                (effect == (int)RgbEffect.Off ||
                 effect == (int)RgbEffect.Rainbow ||
                 effect == (int)RgbEffect.Heat ||
                 effect == (int)RgbEffect.Smart))
            {
                SetRgbEffect(RgbEffect.Static);
            }
        }

        private void RgbConnect_Click(object sender, RoutedEventArgs e)
        {
            ConnectRgb();
        }

        private static void TrySetDirectMode(object client, int index)
        {
            // Ativa o modo de cores individuais, se o dispositivo suportar.
            try
            {
                var method = client.GetType()
                    .GetMethod("SetCustomMode", new[] { typeof(int) });

                method?.Invoke(client, new object[] { index });
            }
            catch (Exception)
            {
                // segue sem o modo direto
            }
        }

        private System.Diagnostics.Process openRgbProcess = null!;
        private bool rgbConnecting;

        private static bool IsPortOpen(int port)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                var task = tcp.ConnectAsync("127.0.0.1", port);
                return task.Wait(300) && tcp.Connected;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Se o OpenRGB estiver na pasta "OpenRGB" ao lado do programa,
        // inicia o servidor sozinho (sem janela) e espera ele ficar pronto.
        private bool EnsureOpenRgbServer()
        {
            if (IsPortOpen(6742))
                return true;

            string exe = System.IO.Path.Combine(
                AppContext.BaseDirectory, "OpenRGB", "OpenRGB.exe");

            if (!System.IO.File.Exists(exe))
                return false;

            try
            {
                var info = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--server",
                    WorkingDirectory = System.IO.Path.GetDirectoryName(exe)!,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                openRgbProcess = System.Diagnostics.Process.Start(info)!;
            }
            catch (Exception)
            {
                return false;
            }

            // A detecção dos dispositivos leva alguns segundos (até ~20 s).
            for (int i = 0; i < 40; i++)
            {
                if (IsPortOpen(6742))
                    return true;

                if (openRgbProcess.HasExited)
                    return false;

                Thread.Sleep(500);
            }

            return false;
        }

        private bool rgbStarted;
        private readonly object rgbClientLock = new();
        private volatile bool rgbApplyRequested;
        private volatile string rgbResultText = "";
        private volatile string rgbLastError = "";

        // Conecta ao OpenRGB uma única vez (com a janela aberta ou só na bandeja).
        private void EnsureRgbStarted()
        {
            if (rgbStarted)
                return;

            rgbStarted = true;
            ConnectRgb();
        }

        // Roda em segundo plano: conecta e espera a lista de dispositivos parar
        // de crescer, porque o OpenRGB continua procurando depois de abrir.
        private (OpenRgbClient Client, List<(string Name, int Leds)> Devices) ConnectAndList()
        {
            var client = new OpenRgbClient();
            client.Connect();

            var list = new List<(string Name, int Leds)>();
            int lastCount = -1;
            int stable = 0;

            for (int i = 0; i < 20; i++)
            {
                var devices = client.GetAllControllerData();

                list.Clear();

                for (int d = 0; d < devices.Length; d++)
                    list.Add((devices[d].Name, devices[d].Leds.Length));

                stable = list.Count == lastCount ? stable + 1 : 0;
                lastCount = list.Count;

                // 4 leituras iguais seguidas: a lista terminou de carregar.
                if (list.Count > 0 && stable >= 4)
                    break;

                Thread.Sleep(1000);
            }

            // Modo de cores individuais em todos os dispositivos com LEDs.
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Leds > 0)
                    TrySetDirectMode(client, i);
            }

            return (client, list);
        }

        private async void ConnectRgb()
        {
            if (rgbConnecting)
                return;

            rgbConnecting = true;
            RgbConnectButton.IsEnabled = false;
            RgbStatus.Text = "Conectando ao OpenRGB...";

            await Task.Run(() => EnsureOpenRgbServer());

            DisconnectRgb();

            try
            {
                RgbStatus.Text =
                    "Procurando dispositivos (pode levar alguns segundos)...";

                var result = await Task.Run(() => ConnectAndList());

                lock (rgbLock)
                {
                    rgbDevices.Clear();
                    rgbSelected.Clear();

                    for (int i = 0; i < result.Devices.Count; i++)
                    {
                        rgbDevices.Add(result.Devices[i]);

                        if (result.Devices[i].Leds > 0)
                            rgbSelected.Add(i);
                    }
                }

                rgbClient = result.Client;
                rgbConnected = true;
                rgbLastError = "";

                rgbCts = new CancellationTokenSource();
                var token = rgbCts.Token;

                rgbThread = new Thread(() => RgbLoop(token))
                {
                    IsBackground = true,
                    Name = "RGB"
                };
                rgbThread.Start();

                RgbStatus.Text =
                    $"Conectado ao OpenRGB · {result.Devices.Count} dispositivos encontrados.";
                RgbStatus.ToolTip = null;
                RgbConnectButton.Content = "Reconectar";
            }
            catch (Exception ex)
            {
                rgbConnected = false;

                RgbStatus.Text =
                    "Desconectado. Coloque o OpenRGB na pasta \"OpenRGB\" ao lado do " +
                    "programa (ou abra-o como administrador e inicie o servidor).";
                RgbStatus.ToolTip = ex.Message;
                RgbConnectButton.Content = "Tentar de novo";

                lock (rgbLock)
                {
                    rgbDevices.Clear();
                    rgbSelected.Clear();
                }
            }

            RgbConnectButton.IsEnabled = true;
            rgbConnecting = false;
            BuildRgbDeviceList();
        }

        private void RgbApply_Click(object sender, RoutedEventArgs e)
        {
            if (!rgbConnected)
            {
                RgbApplyStatus.Text =
                    "Sem conexão com o OpenRGB. Aperte Conectar e espere a lista de dispositivos.";
                return;
            }

            int effect = rgbEffectId;

            // Aplicar uma cor só faz sentido com efeito que usa a cor.
            if (effect == (int)RgbEffect.Off ||
                effect == (int)RgbEffect.Rainbow ||
                effect == (int)RgbEffect.Heat ||
                effect == (int)RgbEffect.Smart)
            {
                SetRgbEffect(RgbEffect.Static);
            }

            RgbApplyStatus.Text = "Aplicando...";
            rgbApplyRequested = true;
        }

        // Mostra o resultado do "Aplicar cor" e erros, a cada ciclo.
        private void UpdateRgbStatus()
        {
            string result = rgbResultText;

            if (result.Length > 0)
            {
                RgbApplyStatus.Text = result;
                rgbResultText = "";
            }

            RgbErrorText.Text = rgbLastError.Length > 0
                ? "Último erro do OpenRGB: " + rgbLastError
                : "";

            if (!rgbConnected && !rgbConnecting &&
                RgbStatus.Text.StartsWith("Conectado"))
            {
                RgbStatus.Text = "Desconectado do OpenRGB. Aperte Reconectar.";
            }
        }

        private void DisconnectRgb()
        {
            rgbConnected = false;
            rgbCts.Cancel();

            var client = rgbClient;
            rgbClient = null!;

            try
            {
                (client as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // ignora
            }
        }

        private void BuildRgbDeviceList()
        {
            RgbDeviceList.Children.Clear();

            int count;

            lock (rgbLock)
            {
                count = rgbDevices.Count;

                for (int i = 0; i < count; i++)
                {
                    int index = i;
                    var device = rgbDevices[i];

                    var button = new Button
                    {
                        Content = $"{device.Name}  ·  {device.Leds} LEDs",
                        Style = (Style)FindResource("BiosButton"),
                        Margin = new Thickness(0, 0, 8, 8),
                        IsEnabled = device.Leds > 0
                    };

                    SetSelected(button, rgbSelected.Contains(i));

                    button.Click += (_, _) =>
                    {
                        bool on;

                        lock (rgbLock)
                        {
                            on = !rgbSelected.Contains(index);

                            if (on)
                                rgbSelected.Add(index);
                            else
                                rgbSelected.Remove(index);
                        }

                        SetSelected(button, on);
                    };

                    RgbDeviceList.Children.Add(button);
                }
            }

            RgbDeviceHint.Text = count == 0
                ? "Nenhum dispositivo RGB disponível."
                : "Clique para incluir ou tirar um dispositivo do controle.";
        }

        private static RgbColor Rgb(double r, double g, double b)
        {
            return new RgbColor(
                (byte)Math.Clamp(Math.Round(r), 0, 255),
                (byte)Math.Clamp(Math.Round(g), 0, 255),
                (byte)Math.Clamp(Math.Round(b), 0, 255));
        }

        private static RgbColor FromHsv(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;

            double c = v * s;
            double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
            double m = v - c;

            double r, g, b;

            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }

            return Rgb((r + m) * 255, (g + m) * 255, (b + m) * 255);
        }

        // Monta as cores de um dispositivo para o instante t (segundos).
        private RgbColor[] BuildFrame(int leds, double t, bool alert)
        {
            var frame = new RgbColor[leds];
            double brightness = rgbBrightness / 100.0;
            int speed = rgbSpeed;

            if (alert)
            {
                // Pisca em vermelho: meio segundo aceso, meio segundo apagado.
                bool on = (int)Math.Floor(t * 2) % 2 == 0;
                var red = on ? Rgb(255, 0, 0) : Rgb(0, 0, 0);

                for (int i = 0; i < leds; i++)
                    frame[i] = red;

                return frame;
            }

            switch ((RgbEffect)rgbEffectId)
            {
                case RgbEffect.Off:
                    {
                        var black = Rgb(0, 0, 0);

                        for (int i = 0; i < leds; i++)
                            frame[i] = black;

                        break;
                    }

                case RgbEffect.Rainbow:
                    {
                        double baseHue = t * (20 + speed * 18);

                        for (int i = 0; i < leds; i++)
                            frame[i] = FromHsv(baseHue + i * 360.0 / leds, 1, brightness);

                        break;
                    }

                case RgbEffect.Smart:
                    {
                        // Cor segue a temperatura; brilho segue o uso do PC.
                        double temp = Volatile.Read(ref hottest);
                        double load = Volatile.Read(ref aiLoadNow);
                        double k = temp <= 0 ? 0 : Math.Clamp((temp - 40) / 45.0, 0, 1);
                        double level = Math.Clamp(load / 100.0, 0, 1);

                        double glow = level < 0.15
                            ? 0.35 + 0.35 * (0.5 - 0.5 * Math.Cos(2 * Math.PI * t * 0.15))
                            : 0.45 + 0.55 * level;

                        var color = FromHsv(200 - 200 * k, 1, glow * brightness);

                        for (int i = 0; i < leds; i++)
                            frame[i] = color;

                        break;
                    }

                case RgbEffect.Heat:
                    {
                        double temp = Volatile.Read(ref hottest);
                        double k = temp <= 0 ? 0 : Math.Clamp((temp - 35) / 50.0, 0, 1);
                        var color = FromHsv(220 - 220 * k, 1, brightness);

                        for (int i = 0; i < leds; i++)
                            frame[i] = color;

                        break;
                    }

                default:
                    {
                        double factor = brightness;

                        if ((RgbEffect)rgbEffectId == RgbEffect.Breathing)
                        {
                            double wave = 0.5 - 0.5 *
                                Math.Cos(2 * Math.PI * t * (0.1 + speed * 0.08));
                            factor *= 0.08 + 0.92 * wave;
                        }
                        else if ((RgbEffect)rgbEffectId == RgbEffect.Blink)
                        {
                            int phase = (int)Math.Floor(t * (0.6 + speed * 0.4));
                            factor *= phase % 2 == 0 ? 1 : 0;
                        }

                        var color = Rgb(rgbR * factor, rgbG * factor, rgbB * factor);

                        for (int i = 0; i < leds; i++)
                            frame[i] = color;

                        break;
                    }
            }

            return frame;
        }

        // Envia as cores ao OpenRGB em segundo plano (não trava a tela).
        private void RgbLoop(CancellationToken token)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int connectionErrors = 0;

            while (!token.IsCancellationRequested)
            {
                bool animated = false;

                try
                {
                    var client = rgbClient;

                    if (client != null && rgbConnected)
                    {
                        double t = clock.Elapsed.TotalSeconds;
                        bool alert = alertActive && alertRgb;
                        var effect = (RgbEffect)rgbEffectId;

                        bool force = rgbApplyRequested;
                        rgbApplyRequested = false;

                        animated =
                            alert ||
                            effect == RgbEffect.Breathing ||
                            effect == RgbEffect.Rainbow ||
                            effect == RgbEffect.Blink ||
                            effect == RgbEffect.Smart;

                        int[] targets;

                        lock (rgbLock)
                        {
                            targets = (alert
                                ? Enumerable.Range(0, rgbDevices.Count)
                                : (IEnumerable<int>)rgbSelected).ToArray();
                        }

                        var report = new List<string>();
                        int okCount = 0;

                        foreach (int index in targets)
                        {
                            int leds;
                            string name;

                            lock (rgbLock)
                            {
                                bool valid = index >= 0 && index < rgbDevices.Count;
                                leds = valid ? rgbDevices[index].Leds : 0;
                                name = valid ? rgbDevices[index].Name : "";
                            }

                            if (leds <= 0)
                                continue;

                            try
                            {
                                if (force)
                                    TrySetDirectMode(client, index);

                                client.UpdateLeds(index, BuildFrame(leds, t, alert));

                                okCount++;
                                connectionErrors = 0;

                                if (force)
                                    report.Add($"{name}: ok");
                            }
                            catch (Exception ex) when (
                                ex is System.IO.IOException ||
                                ex is System.Net.Sockets.SocketException ||
                                ex is ObjectDisposedException)
                            {
                                throw;      // erro de conexão: tratado abaixo
                            }
                            catch (Exception ex)
                            {
                                // Um dispositivo com problema não pode parar os outros.
                                rgbLastError = $"{name}: {ex.Message}";

                                if (force)
                                    report.Add($"{name}: erro ({ex.Message})");
                            }
                        }

                        if (force)
                        {
                            rgbResultText =
                                $"Cor aplicada em {okCount} de {targets.Length} dispositivo(s). " +
                                string.Join(" | ", report);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Conexão com problema: só desiste depois de várias falhas seguidas.
                    rgbLastError = ex.Message;

                    if (++connectionErrors >= 5)
                        rgbConnected = false;
                }

                Thread.Sleep(animated ? 50 : 500);
            }
        }

        // ---------- IA leve ----------
        // Cálculos simples (média móvel, tendência, aprendizado do repouso)
        // que rodam uma vez por segundo, junto com a leitura dos sensores.

        private sealed class ThermalTracker
        {
            public double Smooth;       // temperatura suavizada
            public double Slope;        // tendência em °C por segundo
            public double Baseline;     // temperatura em repouso (aprendida)

            private bool started;

            public void Update(double temp, double load)
            {
                if (temp <= 0)
                    return;

                if (!started)
                {
                    Smooth = temp;
                    started = true;
                    return;
                }

                double previous = Smooth;
                Smooth += 0.3 * (temp - Smooth);
                Slope += 0.3 * ((Smooth - previous) - Slope);

                // Aprende o "repouso" só quando o PC está parado e estável.
                if (load >= 0 && load < 8 && Math.Abs(Slope) < 0.15)
                {
                    Baseline = Baseline <= 0
                        ? Smooth
                        : Baseline + 0.01 * (Smooth - Baseline);
                }
            }
        }

        private static readonly (double Temp, double Percent)[] AiCurve =
            { (30, 25), (45, 30), (55, 40), (65, 58), (75, 80), (82, 100) };

        private readonly ThermalTracker aiSystem = new();
        private readonly ThermalTracker aiGpu = new();
        private double aiBias;              // -1 silencioso ... +1 desempenho
        private double aiLoadNow;           // maior uso entre CPU e GPU
        private double aiLastTarget;
        private double aiPrevLoad;
        private int aiBoostTicks;
        private int aiRiseTicks;
        private bool aiAlerts;
        private RgbEffect aiPrevRgb = RgbEffect.Static;

        private void InitAi()
        {
            AiBiasSlider.ValueChanged += AiBiasSlider_Changed;
            HighlightAi();
        }

        private void HighlightAi()
        {
            SetSelected(AiFansButton, currentMode == FanMode.Smart);
            SetSelected(AiRgbButton, rgbEffectId == (int)RgbEffect.Smart);
            SetSelected(AiAlertsButton, aiAlerts);
        }

        private void SetAiRgb(bool on)
        {
            if (on && rgbEffectId != (int)RgbEffect.Smart)
            {
                aiPrevRgb = (RgbEffect)rgbEffectId;
                SetRgbEffect(RgbEffect.Smart);
            }
            else if (!on && rgbEffectId == (int)RgbEffect.Smart)
            {
                SetRgbEffect(aiPrevRgb == RgbEffect.Smart
                    ? RgbEffect.Static
                    : aiPrevRgb);
            }
        }

        private void AiToggle_Click(object sender, RoutedEventArgs e)
        {
            switch ((sender as Button)?.Tag?.ToString())
            {
                case "Fans":
                    SetMode(currentMode == FanMode.Smart
                        ? FanMode.Auto
                        : FanMode.Smart);
                    break;

                case "Rgb":
                    SetAiRgb(rgbEffectId != (int)RgbEffect.Smart);
                    break;

                case "Alerts":
                    aiAlerts = !aiAlerts;
                    aiRiseTicks = 0;
                    break;
            }

            HighlightAi();
        }

        private void AiAll_Click(object sender, RoutedEventArgs e)
        {
            bool on = (sender as Button)?.Tag?.ToString() == "On";

            if (on)
            {
                SetMode(FanMode.Smart);
            }
            else if (currentMode == FanMode.Smart)
            {
                SetMode(FanMode.Auto);
            }

            SetAiRgb(on);
            aiAlerts = on;
            aiRiseTicks = 0;

            HighlightAi();
        }

        private void AiBiasSlider_Changed(
            object sender,
            RoutedPropertyChangedEventArgs<double> e)
        {
            aiBias = e.NewValue / 10.0;

            AiBiasText.Text = e.NewValue == 0
                ? "Equilibrado"
                : e.NewValue < 0
                    ? "Mais silencioso"
                    : "Mais desempenho";
        }

        // Chamado a cada ciclo: atualiza o que a IA "sabe" sobre o PC.
        private void UpdateAi()
        {
            double load = Math.Max(cpuLoad, gpuLoad);

            aiSystem.Update(hottest, load);
            aiGpu.Update(gpuTemp, gpuLoad);

            // Salto de uso: reforço curto nas ventoinhas antes de esquentar.
            if (load - aiPrevLoad > 25)
                aiBoostTicks = 10;
            else if (aiBoostTicks > 0)
                aiBoostTicks--;

            aiPrevLoad = load;
            Volatile.Write(ref aiLoadNow, load);

            // Reconhece o programa em foco e o que já aprendeu sobre ele.
            UpdateAiApp(load);
            aiFloor = AppFloor(load);

            // Salva o aprendizado a cada minuto.
            if (++saveTicks >= 60)
            {
                saveTicks = 0;
                SaveSettings();
            }

            if (PageAi.Visibility == Visibility.Visible)
                RefreshAiPanel(load);
        }

        private void RefreshAiPanel(double load)
        {
            var tr = aiSystem;

            string state;

            if (tr.Smooth <= 0)
                state = "Aprendendo...";
            else if (tr.Smooth >= alertLimit - 5)
                state = "Aquecendo demais";
            else if (load >= 60)
                state = "Carga alta";
            else if (load >= 20)
                state = "Uso moderado";
            else
                state = "Ocioso";

            AiState.Text = state;
            AiTempText.Text = tr.Smooth > 0 ? $"{tr.Smooth:F0} °C" : "-- °C";
            AiSlopeText.Text = tr.Smooth > 0 ? $"{tr.Slope:+0.0;-0.0;0.0} °C/s" : "--";
            AiBaseText.Text = tr.Baseline > 0 ? $"{tr.Baseline:F0} °C" : "aprendendo";

            var parts = new List<string>
            {
                currentMode == FanMode.Smart
                    ? $"Ventoinhas em {aiLastTarget:F0} %"
                    : "Ventoinhas: IA desligada",
                rgbEffectId == (int)RgbEffect.Smart
                    ? "RGB reagindo ao PC"
                    : "RGB: IA desligada",
                aiAlerts
                    ? "Alertas inteligentes ativos"
                    : "Alertas inteligentes desligados"
            };

            AiDetail.Text = string.Join("  ·  ", parts);
            RefreshAiApps();
        }

        private double AiTarget(ThermalTracker tr)
        {
            // Em ambiente quente o PC "descansa" mais alto: ajusta o ponto
            // de partida, sem mexer na faixa de temperaturas perigosas.
            double shift = tr.Baseline > 0
                ? Math.Clamp(tr.Baseline - 40, 0, 12)
                : 0;
            double taper = Math.Clamp((70 - tr.Smooth) / 30.0, 0, 1);

            // Se está subindo, já olha para onde a temperatura vai.
            double predicted = tr.Smooth + Math.Max(tr.Slope, 0) * 8.0;

            double effective =
                Math.Max(tr.Smooth, predicted) - shift * taper + aiBias * 5.0;

            double target = CurvePercent(AiCurve, effective);

            if (aiBoostTicks > 0)
                target += 10;

            // Programa conhecido por esquentar: não espera a temperatura subir.
            target = Math.Max(target, aiFloor);

            if (tr.Smooth >= 80)
                target = 100;

            return Math.Clamp(Math.Round(target), MinFanPercent, 100);
        }

        private void ApplySmartFans()
        {
            if (currentMode != FanMode.Smart)
                return;

            double sum = 0;
            int count = 0;

            foreach (var card in fanCards.Values)
            {
                if (card.Control == null || card.Manual)
                    continue;

                var tracker = card.IsGpu && gpuTemp > 0 ? aiGpu : aiSystem;

                if (tracker.Smooth <= 0)
                {
                    if (card.Curve)
                        ApplyAuto(card);

                    continue;
                }

                double target = AiTarget(tracker);

                // Sobe rápido, desce devagar: evita variação de barulho.
                if (card.Curve && target < card.LastApplied)
                    target = Math.Max(target, card.LastApplied - 3);

                if (card.Curve &&
                    Math.Abs(target - card.LastApplied) < 2 &&
                    target < 100)
                {
                    sum += card.LastApplied;
                    count++;
                    continue;
                }

                ApplyCurvePercent(card, (float)target, "IA");
                sum += target;
                count++;
            }

            if (count > 0)
                aiLastTarget = sum / count;
        }

        // Alertas que olham além do limite fixo de temperatura.
        private void UpdateSmartAlerts()
        {
            if (!aiAlerts || alertActive || DateTime.Now < alertSnoozeUntil)
                return;

            // 1) Aquecimento rápido demais.
            if (aiSystem.Smooth >= 70 && aiSystem.Slope > 2.0)
                aiRiseTicks++;
            else
                aiRiseTicks = 0;

            if (aiRiseTicks >= 3)
            {
                aiRiseTicks = 0;

                StartAlert(
                    $"A IA detectou aquecimento rápido: {aiSystem.Smooth:F0} °C " +
                    $"(+{aiSystem.Slope:F1} °C/s).",
                    false,
                    true);

                return;
            }

            // 2) Ventoinha parada mesmo com comando para girar.
            foreach (var card in fanCards.Values)
            {
                bool stalled =
                    card.Control != null &&
                    card.Rpm >= 0 &&
                    card.Rpm < 100 &&
                    card.AppliedPercent >= 40;

                card.StallTicks = stalled ? card.StallTicks + 1 : 0;

                if (card.StallTicks >= 10)
                {
                    card.StallTicks = 0;

                    StartAlert(
                        $"A IA detectou uma ventoinha parada: {card.Name} " +
                        $"(comando em {card.AppliedPercent:F0} %).",
                        false,
                        true);

                    return;
                }
            }
        }

        // ---------- IA: reconhece o programa em foco e aprende com ele ----------

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private static readonly string[] IgnoredApps =
        {
            "explorer", "searchhost", "searchapp", "shellexperiencehost",
            "startmenuexperiencehost", "lockapp", "applicationframehost",
            "textinputhost", "systemsettings", "dwm"
        };

        private static readonly string[] GameFolders =
        {
            "steamapps", "epic games", "gog galaxy", "riot games", "battle.net",
            "xboxgames", "ea games", "origin games", "ubisoft", "rockstar games"
        };

        private readonly Dictionary<uint, (string Name, bool IsGame)> pidCache = new();
        private readonly Dictionary<string, AppProfile> appProfiles = new();
        private string aiApp = "";          // chave (minúsculas) do programa em foco
        private string aiAppName = "";
        private bool aiAppIsGame;
        private bool aiSessionCounted;
        private int aiAppIdleTicks;
        private int appRefreshTicks = 5;
        private int saveTicks;
        private double aiFloor;             // mínimo de ventoinha aprendido para o programa

        private static string SettingsPath =>
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SmartController",
                "settings.json");

        // Descobre qual programa está em primeiro plano (barato: 1 vez por segundo).
        private (string Name, bool IsGame, bool Self) ReadForegroundApp()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();

                if (hwnd == IntPtr.Zero)
                    return ("", false, false);

                GetWindowThreadProcessId(hwnd, out uint pid);

                if (pid == 0)
                    return ("", false, false);

                if (pid == (uint)Environment.ProcessId)
                    return ("", false, true);

                if (!pidCache.TryGetValue(pid, out var info))
                {
                    using var process =
                        System.Diagnostics.Process.GetProcessById((int)pid);

                    string name = process.ProcessName;
                    bool game = false;

                    try
                    {
                        string path = (process.MainModule?.FileName ?? "")
                            .ToLowerInvariant();

                        game = GameFolders.Any(f => path.Contains(f));
                    }
                    catch (Exception)
                    {
                        // sem acesso ao caminho: segue como programa comum
                    }

                    info = (name, game);

                    if (pidCache.Count > 300)
                        pidCache.Clear();

                    pidCache[pid] = info;
                }

                return (info.Name, info.IsGame, false);
            }
            catch (Exception)
            {
                return ("", false, false);
            }
        }

        private void UpdateAiApp(double load)
        {
            var fg = ReadForegroundApp();
            string key = fg.Name.ToLowerInvariant();
            bool ignored = key.Length == 0 || IgnoredApps.Contains(key);

            if (fg.Self || ignored)
            {
                // Você está no Smart Controller ou na área de trabalho:
                // mantém o último programa enquanto o PC seguir sob carga.
                if (aiApp.Length > 0)
                {
                    if (load >= 30)
                        aiAppIdleTicks = 0;
                    else if (++aiAppIdleTicks > 30)
                        aiApp = "";
                }
            }
            else
            {
                if (aiApp != key)
                {
                    aiApp = key;
                    aiAppName = fg.Name;
                    aiAppIsGame = fg.IsGame;
                    aiSessionCounted = false;
                }

                aiAppIdleTicks = 0;
            }

            if (aiApp.Length > 0)
                LearnApp(load);
        }

        private void LearnApp(double load)
        {
            // Só aprende quando o programa realmente pesa no PC.
            if (load < 30 || aiSystem.Smooth <= 0)
                return;

            if (!appProfiles.TryGetValue(aiApp, out var p))
            {
                p = new AppProfile { Name = aiAppName };
                appProfiles[aiApp] = p;
            }

            if (aiAppIsGame)
                p.IsGame = true;

            if (!aiSessionCounted)
            {
                p.Sessions++;
                aiSessionCounted = true;
            }

            p.Minutes += 1.0 / 60.0;
            p.AvgLoad = p.AvgLoad <= 0 ? load : p.AvgLoad + 0.02 * (load - p.AvgLoad);
            p.MaxTemp = Math.Max(p.MaxTemp, aiSystem.Smooth);
            p.HeatRate = Math.Min(5, Math.Max(p.HeatRate * 0.999, aiSystem.Slope));

            if (currentMode == FanMode.Smart)
                p.PeakFan = Math.Max(p.PeakFan, aiLastTarget);

            p.LastSeen = DateTime.Now;
        }

        // Programas que já esquentaram o PC antes: sobe as ventoinhas na frente.
        private double AppFloor(double load)
        {
            if (aiApp.Length == 0 || load < 20)
                return 0;

            if (!appProfiles.TryGetValue(aiApp, out var p) || p.Minutes < 2)
                return 0;

            double heat = Math.Clamp((p.MaxTemp - 60) / 25.0, 0, 1);
            double floor = p.PeakFan * 0.75 * heat;

            if (aiSystem.Smooth < 50)
                floor *= 0.6;

            return Math.Clamp(floor, 0, 85);
        }

        private static void AddAppCell(Grid row, string text, int column, bool header, bool right)
        {
            var cell = new TextBlock
            {
                Text = text,
                FontSize = header ? 12 : 13,
                FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Hex(header ? "#8A8A8A" : "#D0D0D0"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = right ? TextAlignment.Right : TextAlignment.Left,
                Margin = new Thickness(0, 4, 0, 4)
            };

            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }

        private static Grid AppRow(
            string a, string b, string c, string d, string e, bool header)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });

            for (int i = 0; i < 4; i++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(i == 3 ? 100 : 76)
                });
            }

            AddAppCell(row, a, 0, header, false);
            AddAppCell(row, b, 1, header, true);
            AddAppCell(row, c, 2, header, true);
            AddAppCell(row, d, 3, header, true);
            AddAppCell(row, e, 4, header, true);
            return row;
        }

        private void RefreshAiApps()
        {
            if (aiApp.Length == 0)
            {
                AiAppName.Text = "Nenhum";
                AiAppInfo.Text =
                    "Abra um programa ou jogo. A IA reconhece o que está em foco.";
            }
            else
            {
                bool known = appProfiles.TryGetValue(aiApp, out var p);
                bool game = aiAppIsGame || (known && p!.IsGame);
                string kind = game ? "Jogo" : "Programa";

                AiAppName.Text = known ? p!.Name : aiAppName;

                AiAppInfo.Text = known && p!.Minutes >= 2
                    ? $"{kind} conhecido · {p.Sessions} sessões · máx. {p.MaxTemp:F0} °C · " +
                      $"ventoinhas aprendidas: {p.PeakFan:F0} %"
                    : $"{kind} em foco. A IA está aprendendo como ele pesa no PC.";
            }

            // A lista é refeita a cada 5 segundos.
            if (++appRefreshTicks < 5)
                return;

            appRefreshTicks = 0;
            AiAppList.Children.Clear();

            if (appProfiles.Count == 0)
            {
                AiAppList.Children.Add(new TextBlock
                {
                    Text = "Ainda nenhum. Use um programa pesado ou jogue um pouco.",
                    FontSize = 13,
                    Foreground = Hex("#8A8A8A")
                });

                return;
            }

            AiAppList.Children.Add(
                AppRow("Programa", "Sessões", "Uso", "Máx.", "Ventoinha", true));

            foreach (var app in appProfiles.Values
                         .OrderByDescending(a => a.Minutes)
                         .Take(8))
            {
                AiAppList.Children.Add(AppRow(
                    app.IsGame ? app.Name + " (jogo)" : app.Name,
                    app.Sessions.ToString(),
                    $"{app.AvgLoad:F0} %",
                    $"{app.MaxTemp:F0} °C",
                    $"{app.PeakFan:F0} %",
                    false));
            }
        }

        private void AiForget_Click(object sender, RoutedEventArgs e)
        {
            appProfiles.Clear();
            appRefreshTicks = 5;
            SaveSettings();
            RefreshAiApps();
        }

        // ---------- Configurações salvas ----------

        private void LoadSettings()
        {
            AppSettings st;

            try
            {
                st = System.IO.File.Exists(SettingsPath)
                    ? System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
                          System.IO.File.ReadAllText(SettingsPath)) ?? new AppSettings()
                    : new AppSettings();
            }
            catch (Exception)
            {
                st = new AppSettings();
            }

            // RGB
            RgbRedSlider.Value = Math.Clamp(st.R, 0, 255);
            RgbGreenSlider.Value = Math.Clamp(st.G, 0, 255);
            RgbBlueSlider.Value = Math.Clamp(st.B, 0, 255);
            RgbBrightnessSlider.Value = Math.Clamp(st.Brightness, 0, 100);
            RgbSpeedSlider.Value = Math.Clamp(st.Speed, 1, 10);

            if (Enum.IsDefined(typeof(RgbEffect), st.RgbEffect))
                SetRgbEffect((RgbEffect)st.RgbEffect);

            // Alertas
            alertEnabled = st.AlertEnabled;
            alertToast = st.AlertToast;
            alertRgb = st.AlertRgb;
            AlertLimitSlider.Value = Math.Clamp(st.AlertLimit, 60, 100);
            HighlightAlert();

            // IA
            closeToTray = st.CloseToTray;
            autoStartWanted = st.AutoStart;
            aiAlerts = st.AiAlerts;
            AiBiasSlider.Value = Math.Clamp(Math.Round(st.AiBias * 10), -10, 10);

            appProfiles.Clear();

            foreach (var item in st.Apps)
                appProfiles[item.Key] = item.Value;

            // Ventoinhas: na primeira vez já começa com a IA.
            // O modo Manual nunca é restaurado, por segurança.
            if (st.FanMode < 0)
                SetMode(FanMode.Smart);
            else if (Enum.IsDefined(typeof(FanMode), st.FanMode) &&
                     st.FanMode != (int)FanMode.Manual)
                SetMode((FanMode)st.FanMode);

            HighlightAi();
        }

        private void SaveSettings()
        {
            try
            {
                // Durante o teste de estresse o modo é temporário.
                var mode = stressRunning && stressChangedMode
                    ? stressPrevMode
                    : currentMode;

                var st = new AppSettings
                {
                    FanMode = (int)(mode == FanMode.Manual ? FanMode.Auto : mode),
                    RgbEffect = rgbEffectId,
                    R = rgbR,
                    G = rgbG,
                    B = rgbB,
                    Brightness = rgbBrightness,
                    Speed = rgbSpeed,
                    AlertEnabled = alertEnabled,
                    AlertToast = alertToast,
                    AlertRgb = alertRgb,
                    AlertLimit = alertLimit,
                    AiAlerts = aiAlerts,
                    AiBias = aiBias,
                    CloseToTray = closeToTray,
                    AutoStart = autoStartWanted,
                    Apps = new Dictionary<string, AppProfile>(appProfiles)
                };

                System.IO.Directory.CreateDirectory(
                    System.IO.Path.GetDirectoryName(SettingsPath)!);

                System.IO.File.WriteAllText(
                    SettingsPath,
                    System.Text.Json.JsonSerializer.Serialize(
                        st,
                        new System.Text.Json.JsonSerializerOptions
                        {
                            WriteIndented = true
                        }));
            }
            catch (Exception)
            {
                // sem permissão de escrita: segue sem salvar
            }
        }

        // ---------- Seletor de cor em anel ----------

        private double rgbHue = 22;         // laranja
        private bool rgbDarkTab;
        private bool rgbSyncing;

        private static readonly (string Name, string Hex)[] RgbDarkSwatchList =
        {
            ("Vinho", "#7A0F2B"), ("Vermelho escuro", "#8B0000"), ("Marrom", "#5C3317"),
            ("Laranja escuro", "#B34700"), ("Verde escuro", "#0B5D1E"),
            ("Azul-marinho", "#0A1F5C"), ("Roxo escuro", "#3B0F6B"),
            ("Azul petróleo", "#0B4F5C"), ("Cinza", "#4A4A4A")
        };

        private void BuildSwatches()
        {
            RgbSwatches.Children.Clear();

            var list = rgbDarkTab ? RgbDarkSwatchList : RgbSwatchList;

            foreach (var swatch in list)
            {
                var color = (Color)ColorConverter.ConvertFromString(swatch.Hex);

                var dot = new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(15),
                    Background = new SolidColorBrush(color),
                    BorderBrush = Hex("#3A3A3A"),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 0, 8, 8),
                    Cursor = Cursors.Hand,
                    ToolTip = swatch.Name
                };

                dot.MouseLeftButtonUp += (_, _) =>
                {
                    RgbRedSlider.Value = color.R;
                    RgbGreenSlider.Value = color.G;
                    RgbBlueSlider.Value = color.B;
                    SetRgbEffect(RgbEffect.Static);
                };

                RgbSwatches.Children.Add(dot);
            }
        }

        private void HighlightRgbTab()
        {
            SetSelected(RgbTabVivid, !rgbDarkTab);
            SetSelected(RgbTabDark, rgbDarkTab);
        }

        private void RgbTab_Click(object sender, RoutedEventArgs e)
        {
            rgbDarkTab = (sender as Button)?.Tag?.ToString() == "Dark";

            if (rgbDarkTab)
            {
                RgbToneSlider.Minimum = 10;
                RgbToneSlider.Maximum = 60;
                RgbToneSlider.Value = 35;
                RgbToneLabel.Text = "Brilho da cor";
            }
            else
            {
                RgbToneSlider.Minimum = 0;
                RgbToneSlider.Maximum = 100;
                RgbToneSlider.Value = 100;
                RgbToneLabel.Text = "Intensidade";
            }

            HighlightRgbTab();
            BuildSwatches();
            ApplyHsv();
        }

        // Aplica matiz + intensidade (ou brilho) como cor das luzes.
        private void ApplyHsv()
        {
            double tone = RgbToneSlider.Value / 100.0;
            double s = rgbDarkTab ? 1.0 : tone;
            double v = rgbDarkTab ? tone : 1.0;

            RgbRing.Saturation = s;
            RgbRing.Value = v;
            RgbRing.Hue = rgbHue;

            var color = HueRing.HsvToColor(rgbHue, s, v);

            rgbSyncing = true;
            RgbRedSlider.Value = color.R;
            RgbGreenSlider.Value = color.G;
            RgbBlueSlider.Value = color.B;
            rgbSyncing = false;
        }

        private void OnRingHue(double hue)
        {
            rgbHue = hue;
            ApplyHsv();
        }

        private void RgbToneSlider_Changed(
            object sender,
            RoutedPropertyChangedEventArgs<double> e)
        {
            RgbToneText.Text = $"{Math.Round(e.NewValue)} %";
            ApplyHsv();
        }

        // Quando a cor muda pelo ajuste fino ou pela paleta, move o marcador do anel.
        private void SyncRingFromRgb()
        {
            HueRing.RgbToHsv(
                (byte)rgbR, (byte)rgbG, (byte)rgbB,
                out double h, out double sat, out double val);

            if (sat > 0.05 && val > 0.05)
                rgbHue = h;

            RgbRing.Hue = rgbHue;
        }

        // ---------- Administrador ----------

        private void InitAdmin()
        {
            bool admin = App.IsAdministrator();

            AdminText.Text = admin
                ? "● Administrador"
                : "● Sem administrador: sensores, ventoinhas e RGB ficam limitados";

            AdminText.Foreground = Hex(admin ? "#4ADE80" : "#E5484D");
            AdminRestartButton.Visibility = admin
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void AdminRestart_Click(object sender, RoutedEventArgs e)
        {
            if (App.RestartAsAdministrator())
                Application.Current.Shutdown();
        }

        // ---------- Segundo plano (bandeja do sistema) ----------

        private System.Windows.Forms.NotifyIcon trayIcon = null!;
        private System.Windows.Forms.ToolStripItem trayStopAlertItem = null!;
        private bool closeToTray = true;
        private bool autoStartWanted = true;
        private bool exiting;
        private bool trayTipShown;

        private const string AutoStartTask = "SmartControllerAI";

        private void InitTray()
        {
            try
            {
                var menu = new System.Windows.Forms.ContextMenuStrip();

                menu.Items.Add("Abrir", null, (_, _) => ShowFromTray());

                trayStopAlertItem = menu.Items.Add(
                    "Parar alerta", null, (_, _) => StopAlert());
                trayStopAlertItem.Enabled = false;

                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                menu.Items.Add("Sair", null, (_, _) => ExitApplication());

                trayIcon = new System.Windows.Forms.NotifyIcon
                {
                    Icon = System.Drawing.Icon.ExtractAssociatedIcon(
                               Environment.ProcessPath ?? "")
                           ?? System.Drawing.SystemIcons.Application,
                    Text = "Smart Controller AI",
                    Visible = true,
                    ContextMenuStrip = menu
                };

                trayIcon.MouseClick += (_, e) =>
                {
                    if (e.Button == System.Windows.Forms.MouseButtons.Left)
                        ShowFromTray();
                };
            }
            catch (Exception)
            {
                // sem ícone na bandeja: a janela volta a fechar normalmente
                trayIcon = null!;
            }
        }

        // Chamado quando o programa inicia só na bandeja (sem abrir a janela).
        public void BackgroundStart()
        {
            EnsureRgbStarted();
        }

        public void ShowFromTray()
        {
            Show();

            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            Activate();
        }

        private void ExitApplication()
        {
            exiting = true;
            Close();
            Application.Current.Shutdown();
        }

        private void UpdateTray()
        {
            if (trayIcon == null)
                return;

            string cpu = cpuTemp > 0 ? $"CPU {cpuTemp:F0}°C" : "CPU --";
            string gpu = gpuTemp > 0 ? $"GPU {gpuTemp:F0}°C" : "GPU --";

            trayIcon.Text = $"Smart Controller AI · {cpu} · {gpu}";
            trayStopAlertItem.Enabled = alertActive;
        }

        // Fechar a janela só esconde (se a opção estiver ligada).
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!exiting && closeToTray && trayIcon != null)
            {
                e.Cancel = true;
                Hide();

                if (!trayTipShown)
                {
                    trayTipShown = true;

                    trayIcon.ShowBalloonTip(
                        3000,
                        "Smart Controller AI",
                        "Continua rodando em segundo plano. Para sair, use o ícone da bandeja.",
                        System.Windows.Forms.ToolTipIcon.Info);
                }

                return;
            }

            base.OnClosing(e);
        }

        private static int RunSchtasks(string arguments)
        {
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo("schtasks.exe", arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = System.Diagnostics.Process.Start(info)!;

                if (!process.WaitForExit(10000))
                    return -1;

                return process.ExitCode;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static bool IsAutoStartEnabled()
        {
            return RunSchtasks($"/Query /TN \"{AutoStartTask}\"") == 0;
        }

        // Tarefa agendada no logon, com privilégio máximo: abre como administrador
        // sem aviso, e sem o limite de 72 horas que o agendador coloca por padrão.
        private static bool SetAutoStart(bool enable)
        {
            if (!enable)
                return RunSchtasks($"/Delete /TN \"{AutoStartTask}\" /F") == 0;

            string exe = Environment.ProcessPath ?? "";
            string dir = System.IO.Path.GetDirectoryName(exe) ?? "";
            string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;

            string Esc(string v) => System.Security.SecurityElement.Escape(v) ?? "";

            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\n" +
                "  <RegistrationInfo><Description>Smart Controller AI em segundo plano</Description></RegistrationInfo>\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + Esc(user) + "</UserId></LogonTrigger></Triggers>\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + Esc(user) + "</UserId>" +
                "<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\n" +
                "  <Settings>\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\n" +
                "    <AllowHardTerminate>true</AllowHardTerminate>\n" +
                "    <StartWhenAvailable>true</StartWhenAvailable>\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\n" +
                "    <Enabled>true</Enabled>\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\n" +
                "    <Priority>7</Priority>\n" +
                "  </Settings>\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + Esc(exe) + "</Command>" +
                "<Arguments>--background</Arguments><WorkingDirectory>" + Esc(dir) +
                "</WorkingDirectory></Exec></Actions>\n" +
                "</Task>\n";

            string file = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "SmartControllerAI_task.xml");

            try
            {
                System.IO.File.WriteAllText(file, xml, System.Text.Encoding.Unicode);

                return RunSchtasks(
                    $"/Create /TN \"{AutoStartTask}\" /XML \"{file}\" /F") == 0;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                try { System.IO.File.Delete(file); } catch (Exception) { }
            }
        }

        private void InitSettings()
        {
            if (!autoStartWanted)
            {
                HighlightSettings(false);
                return;
            }

            // Sempre que o programa abre, confirma que o início automático existe
            // e aponta para este .exe (cobre mudança de pasta ou publicação nova).
            HighlightSettings(true);

            Task.Run(() => SetAutoStart(true)).ContinueWith(t =>
            {
                bool ok = t.Status == TaskStatus.RanToCompletion && t.Result;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!ok)
                    {
                        SettingsStatus.Text =
                            "Não foi possível ativar o início automático. " +
                            "Confirme que o programa está como administrador.";
                    }

                    HighlightSettings(ok);
                }));
            });
        }

        private void HighlightSettings(bool autoStart)
        {
            SetSelected(SetTrayButton, closeToTray);
            SetSelected(SetAutoStartButton, autoStart);
        }

        private void SettingToggle_Click(object sender, RoutedEventArgs e)
        {
            switch ((sender as Button)?.Tag?.ToString())
            {
                case "Tray":
                    closeToTray = !closeToTray;
                    SettingsStatus.Text = closeToTray
                        ? "Ao fechar a janela, o programa continua na bandeja."
                        : "Ao fechar a janela, o programa fecha de vez.";
                    break;

                case "AutoStart":
                    bool want = !autoStartWanted;
                    bool ok = SetAutoStart(want);

                    if (ok)
                        autoStartWanted = want;

                    SettingsStatus.Text = ok
                        ? (want
                            ? "Ativado: o programa abre na bandeja quando você entrar no Windows."
                            : "Desativado: o programa não abre mais com o Windows.")
                        : "Não foi possível alterar. Confirme que o programa está como administrador.";
                    break;
            }

            HighlightSettings(autoStartWanted);
            SaveSettings();
        }

        private void ExitApp_Click(object sender, RoutedEventArgs e)
        {
            ExitApplication();
        }

        // ---------- Barra de título escura ----------

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd, int attribute, ref int value, int size);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;

                int dark = 1;
                if (DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref dark, sizeof(int));

                // Windows 11: cor da barra igual ao fundo do programa.
                int caption = 0x000A0A0A;
                DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            }
            catch (Exception)
            {
                // sem suporte: mantém a barra padrão
            }
        }

        // ---------- Tela de sensores organizada ----------

        private static readonly string[] SensorOrder =
        {
            "Temperature", "Load", "Clock", "Fan", "Control",
            "Power", "Voltage", "Current", "Data", "SmallData", "Throughput"
        };

        private const double SensorColumnWidth = 110;

        private sealed class SensorCells
        {
            public TextBlock Value = null!;
            public TextBlock Min = null!;
            public TextBlock Max = null!;
        }

        private readonly Dictionary<string, SensorCells> sensorCells = new();
        private readonly Dictionary<string, bool> nodeOpen = new();
        private readonly List<string> nodeIds = new();
        private readonly Dictionary<string, (double Min, double Max)> sensorRange = new();
        private int sensorViewCount = -1;

        private static int HardwareRank(HardwareType type)
        {
            string n = type.ToString();

            if (n == "Cpu") return 0;
            if (n.StartsWith("Gpu")) return 1;
            if (n == "Memory") return 2;
            if (n == "Motherboard") return 3;
            if (n == "SuperIO") return 4;
            if (n == "Storage") return 5;
            if (n == "Network") return 6;
            return 7;
        }

        private static string HardwareTypeName(string type)
        {
            if (type.StartsWith("Gpu")) return "Placa de vídeo";

            switch (type)
            {
                case "Cpu": return "Processador";
                case "Memory": return "Memória";
                case "Motherboard": return "Placa-mãe";
                case "SuperIO": return "Chip Super I/O";
                case "Storage": return "Armazenamento";
                case "Network": return "Rede";
                case "Cooler": return "Cooler";
                case "EmbeddedController": return "Controlador embarcado";
                case "Psu": return "Fonte";
                case "Battery": return "Bateria";
                default: return type;
            }
        }

        private static string SensorGroupName(string type)
        {
            switch (type)
            {
                case "Temperature": return "Temperaturas";
                case "Load": return "Carga";
                case "Clock": return "Frequências";
                case "Fan": return "Ventoinhas (RPM)";
                case "Control": return "Controles de velocidade";
                case "Power": return "Potência";
                case "Voltage": return "Tensões";
                case "Current": return "Correntes";
                case "Data": return "Dados";
                case "SmallData": return "Dados (pequenos)";
                case "Throughput": return "Taxa de transferência";
                case "Factor": return "Fatores";
                case "Level": return "Níveis";
                case "Frequency": return "Frequência";
                case "Flow": return "Fluxo";
                case "Energy": return "Energia";
                default: return type;
            }
        }

        private static string FormatRate(double bytesPerSecond)
        {
            if (bytesPerSecond >= 1e9) return $"{bytesPerSecond / 1e9:F2} GB/s";
            if (bytesPerSecond >= 1e6) return $"{bytesPerSecond / 1e6:F2} MB/s";
            if (bytesPerSecond >= 1e3) return $"{bytesPerSecond / 1e3:F1} KB/s";
            return $"{bytesPerSecond:F0} B/s";
        }

        private static string FormatNumber(string type, double v)
        {
            switch (type)
            {
                case "Temperature": return $"{v:F1} °C";
                case "Load":
                case "Control":
                case "Level":
                case "Humidity": return $"{v:F1} %";
                case "Fan": return $"{v:F0} RPM";
                case "Clock": return $"{v:F0} MHz";
                case "Power": return $"{v:F1} W";
                case "Voltage": return $"{v:F3} V";
                case "Current": return $"{v:F2} A";
                case "Data": return $"{v:F1} GB";
                case "SmallData": return $"{v:F1} MB";
                case "Throughput": return FormatRate(v);
                case "Frequency": return $"{v:F0} Hz";
                case "Energy": return $"{v:F0} mWh";
                case "Flow": return $"{v:F0} L/h";
                case "Noise": return $"{v:F1} dBA";
                default: return $"{v:F2}";
            }
        }

        private static string FormatSensor(ISensor sensor)
        {
            if (!ValidValue(sensor.Value))
                return "-";

            return FormatNumber(sensor.SensorType.ToString(), sensor.Value!.Value);
        }

        private static string HardwareIcon(string type)
        {
            if (type.StartsWith("Gpu"))
                return "M3,5 H21 V16 H3 Z M8,20 H16 M12,16 V20";

            switch (type)
            {
                case "Memory":
                    return "M3,8 H21 V16 H3 Z M7,8 V16 M11,8 V16 M15,8 V16 M5,16 V19 M9,16 V19 M13,16 V19 M17,16 V19";
                case "Motherboard":
                    return "M4,4 H20 V20 H4 Z M8,8 H12 V12 H8 Z M15,8 H17 M15,12 H17 M8,16 H17";
                case "Storage":
                    return "M4,7 C4,4 20,4 20,7 V17 C20,20 4,20 4,17 Z M4,7 C4,10 20,10 20,7 M4,12 C4,15 20,15 20,12";
                case "Network":
                    return "M3,9 C9,3 15,3 21,9 M6,12 C10,8 14,8 18,12 M9,15 C11,13 13,13 15,15";
                default:
                    return "M7,7 H17 V17 H7 Z M10,10 H14 V14 H10 Z M9,3 V7 M15,3 V7 M9,17 V21 M15,17 V21 M3,9 H7 M3,15 H7 M17,9 H21 M17,15 H21";
            }
        }

        private static string SensorIcon(string type)
        {
            switch (type)
            {
                case "Temperature":
                    return "M10,14 V5 A2,2 0 0 1 14,5 V14 A4,4 0 1 1 10,14 Z";
                case "Load":
                    return "M5,20 V12 M10,20 V6 M15,20 V10 M20,20 V4";
                case "Clock":
                    return "M12,3 A9,9 0 1 0 12.1,3 Z M12,7 V12 L16,14";
                case "Fan":
                    return "M12,3 V9 M12,15 V21 M3,12 H9 M15,12 H21 M10,12 A2,2 0 1 0 14,12 A2,2 0 1 0 10,12";
                case "Control":
                    return "M4,8 H20 M4,16 H20 M9,5 V11 M15,13 V19";
                case "Power":
                case "Voltage":
                case "Current":
                    return "M13,2 L5,13 H11 L10,22 L18,10 H12 Z";
                case "Data":
                case "SmallData":
                    return "M4,7 C4,4 20,4 20,7 V17 C20,20 4,20 4,17 Z M4,7 C4,10 20,10 20,7";
                case "Throughput":
                    return "M7,4 V20 M7,4 L4,7 M7,4 L10,7 M17,20 V4 M17,20 L14,17 M17,20 L20,17";
                default:
                    return "M12,8 A4,4 0 1 0 12.1,8 Z";
            }
        }

        private static Brush ValueBrush(ISensor sensor)
        {
            if (sensor.SensorType == SensorType.Temperature &&
                ValidValue(sensor.Value))
            {
                double t = sensor.Value!.Value;

                if (t >= AlertLimit)
                    return Hex("#E5484D");

                if (t >= 70)
                    return Hex("#FBBF24");
            }

            return Hex("#F2F2F2");
        }

        // Guarda o menor e o maior valor visto de cada sensor.
        private void TrackSensorRanges(
            List<(IHardware Hardware, ISensor Sensor)> samples)
        {
            foreach (var item in samples)
            {
                if (!ValidValue(item.Sensor.Value))
                    continue;

                string id = item.Sensor.Identifier.ToString();
                double v = item.Sensor.Value!.Value;

                if (sensorRange.TryGetValue(id, out var r))
                    sensorRange[id] = (Math.Min(r.Min, v), Math.Max(r.Max, v));
                else
                    sensorRange[id] = (v, v);
            }
        }

        private void UpdateSensorView(
            List<(IHardware Hardware, ISensor Sensor)> samples)
        {
            // Só atualiza quando a tela de sensores está aberta.
            if (PageSensors.Visibility != Visibility.Visible)
                return;

            bool rebuild =
                samples.Count != sensorViewCount ||
                samples.Any(x => !sensorCells.ContainsKey(
                    x.Sensor.Identifier.ToString()));

            if (rebuild)
                BuildSensorView(samples);

            foreach (var item in samples)
            {
                string id = item.Sensor.Identifier.ToString();

                if (!sensorCells.TryGetValue(id, out var cells))
                    continue;

                string type = item.Sensor.SensorType.ToString();

                cells.Value.Text = FormatSensor(item.Sensor);
                cells.Value.Foreground = ValueBrush(item.Sensor);

                if (sensorRange.TryGetValue(id, out var range))
                {
                    cells.Min.Text = FormatNumber(type, range.Min);
                    cells.Max.Text = FormatNumber(type, range.Max);
                }
            }
        }

        private void SetAllNodes(bool open)
        {
            foreach (var id in nodeIds)
                nodeOpen[id] = open;

            sensorViewCount = -1;

            if (monitorReady)
                UpdateSensors();
        }

        private void SensorsExpandAll_Click(object sender, RoutedEventArgs e)
        {
            SetAllNodes(true);
        }

        private void SensorsCollapseAll_Click(object sender, RoutedEventArgs e)
        {
            SetAllNodes(false);
        }

        private void SensorsReset_Click(object sender, RoutedEventArgs e)
        {
            sensorRange.Clear();

            if (monitorReady)
                UpdateSensors();
        }

        private void BuildSensorView(
            List<(IHardware Hardware, ISensor Sensor)> samples)
        {
            SensorList.Children.Clear();
            sensorCells.Clear();
            nodeIds.Clear();
            sensorViewCount = samples.Count;

            var groups = samples
                .GroupBy(x => x.Hardware)
                .OrderBy(g => HardwareRank(g.Key.HardwareType))
                .ThenBy(g => g.Key.Name)
                .ToList();

            SensorSummary.Text =
                $"{groups.Count} componentes · {samples.Count} sensores";

            foreach (var group in groups)
            {
                var hardware = group.Key;
                string hwId = hardware.Identifier.ToString();
                string typeName = hardware.HardwareType.ToString();
                var sensors = group.Select(x => x.Sensor).ToList();

                var typeNodes = new StackPanel();

                var typeGroups = sensors
                    .GroupBy(s => s.SensorType.ToString())
                    .OrderBy(g =>
                    {
                        int r = Array.IndexOf(SensorOrder, g.Key);
                        return r < 0 ? 100 : r;
                    })
                    .ThenBy(g => g.Key);

                foreach (var typeGroup in typeGroups)
                {
                    var rows = new StackPanel();

                    foreach (var sensor in typeGroup.OrderBy(s => s.Index))
                        rows.Children.Add(BuildSensorRow(sensor));

                    bool open =
                        typeGroup.Key == "Temperature" ||
                        typeGroup.Key == "Load" ||
                        typeGroup.Key == "Fan" ||
                        typeGroup.Key == "Control";

                    typeNodes.Children.Add(BuildNode(
                        hwId + "|" + typeGroup.Key,
                        open,
                        SensorIcon(typeGroup.Key),
                        Hex("#FF6A13"),
                        SensorGroupName(typeGroup.Key),
                        $"({typeGroup.Count()})",
                        14,
                        rows));
                }

                bool hardwareOpen =
                    typeName != "Storage" && typeName != "Network";

                SensorList.Children.Add(BuildNode(
                    hwId,
                    hardwareOpen,
                    HardwareIcon(typeName),
                    Hex("#E6E6E6"),
                    hardware.Name,
                    HardwareTypeName(typeName),
                    15,
                    typeNodes));
            }
        }

        // Nó da árvore: seta, ícone, título e filhos que abrem/fecham.
        private StackPanel BuildNode(
            string id,
            bool defaultOpen,
            string iconData,
            Brush iconBrush,
            string title,
            string note,
            double fontSize,
            StackPanel children)
        {
            bool open = nodeOpen.TryGetValue(id, out bool saved)
                ? saved
                : defaultOpen;

            nodeIds.Add(id);

            var arrow = new TextBlock
            {
                Text = open ? "▾" : "▸",
                Width = 18,
                FontSize = 13,
                Foreground = Hex("#8A8A8A"),
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var icon = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(iconData),
                Stroke = iconBrush,
                StrokeThickness = 1.5,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Width = 16,
                Height = 16,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(2, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            var label = new TextBlock
            {
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            label.Inlines.Add(new Run(title)
            {
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold
            });

            if (note.Length > 0)
            {
                label.Inlines.Add(new Run("   " + note)
                {
                    FontSize = 12,
                    Foreground = Hex("#8A8A8A")
                });
            }

            var line = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(4, 7, 4, 7)
            };
            line.Children.Add(arrow);
            line.Children.Add(icon);
            line.Children.Add(label);

            var header = new Border
            {
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                CornerRadius = new CornerRadius(8),
                Child = line
            };
            header.MouseEnter += (_, _) => header.Background = Hex("#1A1A1A");
            header.MouseLeave += (_, _) => header.Background = Brushes.Transparent;

            // Linha vertical da árvore, alinhada com a seta.
            var childBox = new Border
            {
                BorderBrush = Hex("#2A2A2A"),
                BorderThickness = new Thickness(1, 0, 0, 0),
                Margin = new Thickness(13, 0, 0, 0),
                Padding = new Thickness(8, 0, 0, 0),
                Visibility = open ? Visibility.Visible : Visibility.Collapsed,
                Child = children
            };

            header.MouseLeftButtonUp += (_, _) =>
            {
                bool show = childBox.Visibility != Visibility.Visible;
                childBox.Visibility = show
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                arrow.Text = show ? "▾" : "▸";
                nodeOpen[id] = show;
            };

            var node = new StackPanel();
            node.Children.Add(header);
            node.Children.Add(childBox);
            return node;
        }

        private static TextBlock MakeCell(bool strong)
        {
            return new TextBlock
            {
                Text = "-",
                FontSize = 13,
                FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Hex(strong ? "#F2F2F2" : "#9A9A9A"),
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        // Linha de um sensor: nome, valor, mínimo e máximo.
        private Border BuildSensorRow(ISensor sensor)
        {
            var name = new TextBlock
            {
                Text = sensor.Name,
                FontSize = 13,
                Foreground = Hex("#D0D0D0"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 8, 0)
            };

            var cells = new SensorCells
            {
                Value = MakeCell(true),
                Min = MakeCell(false),
                Max = MakeCell(false)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });

            for (int i = 0; i < 3; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(SensorColumnWidth)
                });
            }

            Grid.SetColumn(cells.Value, 1);
            Grid.SetColumn(cells.Min, 2);
            Grid.SetColumn(cells.Max, 3);

            grid.Children.Add(name);
            grid.Children.Add(cells.Value);
            grid.Children.Add(cells.Min);
            grid.Children.Add(cells.Max);

            var row = new Border
            {
                Padding = new Thickness(4, 6, 4, 6),
                CornerRadius = new CornerRadius(6),
                Background = Brushes.Transparent,
                ToolTip = sensor.Identifier.ToString(),
                Child = grid
            };
            row.MouseEnter += (_, _) => row.Background = Hex("#1A1A1A");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;

            sensorCells[sensor.Identifier.ToString()] = cells;
            return row;
        }

        // ---------- Teste de estresse ----------

        private const double StressAbortLimit = 90.0;   // °C: interrompe o teste

        private bool stressRunning;
        private bool stressCpuOn = true;
        private bool stressRamOn = true;
        private bool stressTurbo = true;
        private int stressMinutes = 5;
        private int stressDurationSec;
        private DateTime stressStart;
        private double stressMaxCpu;
        private double stressMaxGpu;
        private FanMode stressPrevMode;
        private bool stressChangedMode;
        private long stressRamBytes;
        private long stressRamErrors;
        private static double stressSink;
        private CancellationTokenSource stressCts = new();
        private readonly List<double> cpuHistory = new();
        private readonly List<double> gpuHistory = new();

        private static void SetSelected(Button button, bool on)
        {
            if (on)
            {
                button.Background = Hex("#FF6A13");
                button.Foreground = Hex("#0A0A0A");
            }
            else
            {
                button.ClearValue(Button.BackgroundProperty);
                button.ClearValue(Button.ForegroundProperty);
            }
        }

        private void HighlightStress()
        {
            SetSelected(StressCpuButton, stressCpuOn);
            SetSelected(StressRamButton, stressRamOn);
            SetSelected(StressTurboButton, stressTurbo);
            SetSelected(StressDur1Button, stressMinutes == 1);
            SetSelected(StressDur5Button, stressMinutes == 5);
            SetSelected(StressDur10Button, stressMinutes == 10);
            SetSelected(StressDur30Button, stressMinutes == 30);
        }

        private void SetStressControlsEnabled(bool enabled)
        {
            StressCpuButton.IsEnabled = enabled;
            StressRamButton.IsEnabled = enabled;
            StressTurboButton.IsEnabled = enabled;
            StressDur1Button.IsEnabled = enabled;
            StressDur5Button.IsEnabled = enabled;
            StressDur10Button.IsEnabled = enabled;
            StressDur30Button.IsEnabled = enabled;
        }

        private void StressOption_Click(object sender, RoutedEventArgs e)
        {
            if (stressRunning)
                return;

            switch ((sender as Button)?.Tag?.ToString())
            {
                case "Cpu": stressCpuOn = !stressCpuOn; break;
                case "Ram": stressRamOn = !stressRamOn; break;
                case "Turbo": stressTurbo = !stressTurbo; break;
            }

            HighlightStress();
        }

        private void StressDuration_Click(object sender, RoutedEventArgs e)
        {
            if (stressRunning)
                return;

            if (int.TryParse((sender as Button)?.Tag?.ToString(), out int minutes))
                stressMinutes = minutes;

            HighlightStress();
        }

        private void StressStart_Click(object sender, RoutedEventArgs e)
        {
            if (stressRunning)
            {
                StopStress("Teste interrompido por você.");
                return;
            }

            if (!monitorReady)
                return;

            if (!stressCpuOn && !stressRamOn)
            {
                StressStatus.Text = "Selecione CPU e/ou RAM para testar.";
                return;
            }

            var answer = MessageBox.Show(
                "O teste leva o computador ao limite e pode deixá-lo lento " +
                "e mais barulhento. Salve seus trabalhos abertos antes de " +
                "continuar.\n\nDeseja iniciar?",
                "Teste de estresse",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (answer == MessageBoxResult.Yes)
                StartStress();
        }

        private static long RamTestBytes()
        {
            var status = new MemoryStatusEx();

            if (!GlobalMemoryStatusEx(status))
                return 0;

            long available = (long)status.ullAvailPhys;
            long reserve = 2L * 1024 * 1024 * 1024;     // deixa 2 GB livres
            long target = Math.Min((long)(available * 0.7), available - reserve);

            const long chunk = 64L * 1024 * 1024;
            target = target / chunk * chunk;

            return target >= chunk ? target : 0;
        }

        private void StartStress()
        {
            stressCts = new CancellationTokenSource();
            var token = stressCts.Token;

            stressRunning = true;
            stressStart = DateTime.Now;
            stressDurationSec = stressMinutes * 60;
            stressMaxCpu = 0;
            stressMaxGpu = 0;
            stressRamBytes = 0;
            stressRamErrors = 0;
            cpuHistory.Clear();
            gpuHistory.Clear();

            StressResultPanel.Visibility = Visibility.Collapsed;
            StressCpuLine.Points = new PointCollection();
            StressGpuLine.Points = new PointCollection();
            StressRamInfo.Text = "";

            // Ventoinhas em Turbo durante o teste (volta ao normal no fim).
            stressChangedMode = false;

            if (stressTurbo && currentMode != FanMode.Turbo)
            {
                stressPrevMode = currentMode;
                stressChangedMode = true;
                SetMode(FanMode.Turbo);
            }

            if (stressCpuOn)
            {
                int threads = Math.Max(1, Environment.ProcessorCount);

                for (int i = 0; i < threads; i++)
                {
                    var worker = new Thread(() => CpuWorker(token))
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.BelowNormal
                    };
                    worker.Start();
                }
            }

            if (stressRamOn)
            {
                long target = RamTestBytes();

                if (target > 0)
                {
                    var worker = new Thread(() => RamWorker(token, target))
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.BelowNormal
                    };
                    worker.Start();
                }
                else
                {
                    StressRamInfo.Text =
                        "Memória livre insuficiente para o teste de RAM.";
                }
            }

            StressStartButton.Content = "Parar teste";
            SetStressControlsEnabled(false);
            StressStatus.Text = "Teste em andamento...";
        }

        private void StopStress(string reason)
        {
            if (!stressRunning)
                return;

            stressRunning = false;
            stressCts.Cancel();

            if (stressChangedMode)
            {
                SetMode(stressPrevMode);
                stressChangedMode = false;
            }

            StressStartButton.Content = "Iniciar teste";
            SetStressControlsEnabled(true);
            StressStatus.Text = reason;

            ShowStressResult(reason);
        }

        private static string TempText(double t)
        {
            return t > 0 ? $"{t:F0} °C" : "sem leitura";
        }

        private void ShowStressResult(string reason)
        {
            double maxHot = Math.Max(stressMaxCpu, stressMaxGpu);

            var sb = new StringBuilder();
            sb.AppendLine(reason);
            sb.AppendLine();
            sb.AppendLine("Temperatura máxima da CPU: " + TempText(stressMaxCpu));
            sb.AppendLine("Temperatura máxima da GPU: " + TempText(stressMaxGpu));

            if (stressRamOn)
            {
                long errors = Interlocked.Read(ref stressRamErrors);
                double gb = Interlocked.Read(ref stressRamBytes) / 1073741824.0;

                if (gb > 0)
                {
                    sb.AppendLine(errors == 0
                        ? $"RAM: {gb:F1} GB testados, sem erros."
                        : $"RAM: {errors} erros detectados. A memória (ou o XMP/overclock) pode estar instável.");
                }
            }

            sb.AppendLine();

            if (maxHot <= 0)
                sb.Append("Não foi possível ler as temperaturas durante o teste.");
            else if (maxHot <= 75)
                sb.Append("Excelente: a refrigeração segurou bem a carga máxima.");
            else if (maxHot <= 85)
                sb.Append("Bom: temperaturas aceitáveis sob carga máxima.");
            else
                sb.Append("Atenção: temperaturas altas sob carga. Verifique pasta térmica, fluxo de ar e ventoinhas.");

            StressResult.Text = sb.ToString();
            StressResultPanel.Visibility = Visibility.Visible;
        }

        // Cálculo pesado em todos os núcleos até o teste terminar.
        private static void CpuWorker(CancellationToken token)
        {
            double x = 1.234567;

            while (!token.IsCancellationRequested)
            {
                for (int i = 1; i < 200000; i++)
                {
                    x = Math.Sqrt(x * 1.0000001 + Math.Sin(i * 0.001)) +
                        Math.Cos(x) * 0.5 + 1.0;
                }

                stressSink = x;
            }
        }

        // Ocupa parte da memória livre e confere o que foi gravado.
        private void RamWorker(CancellationToken token, long targetBytes)
        {
            const int chunk = 64 * 1024 * 1024;
            var blocks = new List<byte[]>();
            long allocated = 0;

            try
            {
                while (allocated + chunk <= targetBytes &&
                       !token.IsCancellationRequested)
                {
                    blocks.Add(new byte[chunk]);
                    allocated += chunk;
                    Interlocked.Exchange(ref stressRamBytes, allocated);
                }

                byte pattern = 0xA5;

                while (!token.IsCancellationRequested)
                {
                    foreach (var block in blocks)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        for (int i = 0; i < block.Length; i += 64)
                            block[i] = pattern;

                        for (int i = 0; i < block.Length; i += 64)
                        {
                            if (block[i] != pattern)
                                Interlocked.Increment(ref stressRamErrors);
                        }
                    }

                    pattern = (byte)~pattern;
                }
            }
            catch (OutOfMemoryException)
            {
                // memória acabou: segue com o que foi alocado
            }
            finally
            {
                blocks.Clear();
                GC.Collect();
            }
        }

        private void UpdateStress()
        {
            StressCpuNow.Text = cpuTemp > 0 ? $"{cpuTemp:F0} °C" : "-- °C";
            StressGpuNow.Text = gpuTemp > 0 ? $"{gpuTemp:F0} °C" : "-- °C";
            StressLoadNow.Text = cpuLoad > 0 ? $"{cpuLoad:F0} %" : "-- %";
            StressFanNow.Text = fanRpm > 0 ? $"{fanRpm:F0} RPM" : "-- RPM";

            if (!stressRunning)
                return;

            double elapsed = (DateTime.Now - stressStart).TotalSeconds;

            stressMaxCpu = Math.Max(stressMaxCpu, cpuTemp);
            stressMaxGpu = Math.Max(stressMaxGpu, gpuTemp);
            StressCpuMax.Text = "Máx.: " + TempText(stressMaxCpu);
            StressGpuMax.Text = "Máx.: " + TempText(stressMaxGpu);

            cpuHistory.Add(cpuTemp);
            gpuHistory.Add(gpuTemp);
            UpdateStressChart();

            double fraction = Math.Clamp(elapsed / stressDurationSec, 0, 1);
            StressProgressFill.Width = StressProgressTrack.ActualWidth * fraction;

            string now = TimeSpan.FromSeconds(
                Math.Min(elapsed, stressDurationSec)).ToString(@"mm\:ss");
            string total = TimeSpan.FromSeconds(stressDurationSec).ToString(@"mm\:ss");
            StressTimeText.Text = now + " / " + total;

            if (stressRamOn)
            {
                double gb = Interlocked.Read(ref stressRamBytes) / 1073741824.0;
                long errors = Interlocked.Read(ref stressRamErrors);

                if (gb > 0)
                    StressRamInfo.Text = $"RAM em teste: {gb:F1} GB · Erros: {errors}";
            }

            // Segurança: interrompe se esquentar demais.
            if (hottest >= StressAbortLimit)
            {
                StopStress($"Interrompido por segurança: {hottest:F0} °C atingidos.");
                return;
            }

            if (elapsed >= stressDurationSec)
                StopStress("Teste concluído.");
        }

        private void UpdateStressChart()
        {
            double w = StressChart.ActualWidth;
            double h = StressChart.ActualHeight;

            if (w <= 0 || h <= 0)
                return;

            StressCpuLine.Points = ChartPoints(cpuHistory, w, h);
            StressGpuLine.Points = ChartPoints(gpuHistory, w, h);
        }

        private PointCollection ChartPoints(List<double> data, double w, double h)
        {
            var points = new PointCollection();
            int span = Math.Max(stressDurationSec - 1, 1);

            for (int i = 0; i < data.Count; i++)
            {
                if (data[i] <= 0)
                    continue;

                double px = w * i / span;
                double py = h - (Math.Clamp(data[i], 20, 100) - 20) / 80.0 * h;
                points.Add(new Point(px, py));
            }

            return points;
        }

        protected override void OnClosed(EventArgs e)
        {
            timer.Stop();
            monitorReady = false;

            stressRunning = false;
            stressCts.Cancel();
            SaveSettings();
            DisconnectRgb();

            if (trayIcon != null)
            {
                trayIcon.Visible = false;
                trayIcon.Dispose();
            }

            try
            {
                if (openRgbProcess != null && !openRgbProcess.HasExited)
                    openRgbProcess.Kill();
            }
            catch (Exception)
            {
                // ignora
            }

            // Devolve todas as ventoinhas ao modo automático.
            foreach (var card in fanCards.Values)
                ApplyAuto(card);

            try
            {
                computer.Close();
            }
            finally
            {
                base.OnClosed(e);
            }
        }
    }

    // O que a IA aprendeu sobre cada programa ou jogo.
    public sealed class AppProfile
    {
        public string Name { get; set; } = "";
        public bool IsGame { get; set; }
        public int Sessions { get; set; }
        public double Minutes { get; set; }     // tempo observado sob carga
        public double AvgLoad { get; set; }     // uso médio (%)
        public double MaxTemp { get; set; }     // maior temperatura vista
        public double HeatRate { get; set; }    // maior velocidade de aquecimento (°C/s)
        public double PeakFan { get; set; }     // maior % de ventoinha usada pela IA
        public DateTime LastSeen { get; set; }
    }

    // Configurações salvas em %AppData%\SmartController\settings.json
    public sealed class AppSettings
    {
        public int FanMode { get; set; } = -1;      // -1 = primeira vez
        public int RgbEffect { get; set; }
        public int R { get; set; } = 255;
        public int G { get; set; } = 106;
        public int B { get; set; } = 19;
        public int Brightness { get; set; } = 100;
        public int Speed { get; set; } = 5;
        public bool AlertEnabled { get; set; } = true;
        public bool AlertToast { get; set; } = true;
        public bool AlertRgb { get; set; } = true;
        public double AlertLimit { get; set; } = 85;
        public bool AiAlerts { get; set; } = true;
        public double AiBias { get; set; }
        public bool CloseToTray { get; set; } = true;
        public bool AutoStart { get; set; } = true;
        public Dictionary<string, AppProfile> Apps { get; set; } = new();
    }

    // Anel fino com todas as cores (matiz). Clique ou arraste para escolher.
    public class HueRing : FrameworkElement
    {
        public static readonly DependencyProperty HueProperty =
            DependencyProperty.Register(nameof(Hue), typeof(double), typeof(HueRing),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty SaturationProperty =
            DependencyProperty.Register(nameof(Saturation), typeof(double), typeof(HueRing),
                new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(nameof(Value), typeof(double), typeof(HueRing),
                new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty RingThicknessProperty =
            DependencyProperty.Register(nameof(RingThickness), typeof(double), typeof(HueRing),
                new FrameworkPropertyMetadata(20.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public double Hue
        {
            get => (double)GetValue(HueProperty);
            set => SetValue(HueProperty, value);
        }

        public double Saturation
        {
            get => (double)GetValue(SaturationProperty);
            set => SetValue(SaturationProperty, value);
        }

        public double Value
        {
            get => (double)GetValue(ValueProperty);
            set => SetValue(ValueProperty, value);
        }

        public double RingThickness
        {
            get => (double)GetValue(RingThicknessProperty);
            set => SetValue(RingThicknessProperty, value);
        }

        public event Action<double> HueChanged;

        private const int Segments = 120;
        private readonly SolidColorBrush[] brushes = new SolidColorBrush[Segments];
        private double cacheS = -1;
        private double cacheV = -1;
        private bool dragging;

        public static Color HsvToColor(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;

            double c = v * s;
            double x = c * (1 - Math.Abs((h / 60) % 2 - 1));
            double m = v - c;

            double r, g, b;

            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }

            return Color.FromRgb(
                (byte)Math.Round((r + m) * 255),
                (byte)Math.Round((g + m) * 255),
                (byte)Math.Round((b + m) * 255));
        }

        public static void RgbToHsv(
            byte r, byte g, byte b,
            out double h, out double s, out double v)
        {
            double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
            double max = Math.Max(rf, Math.Max(gf, bf));
            double min = Math.Min(rf, Math.Min(gf, bf));
            double d = max - min;

            v = max;
            s = max <= 0 ? 0 : d / max;

            if (d <= 0)
                h = 0;
            else if (max == rf)
                h = 60 * (((gf - bf) / d) % 6);
            else if (max == gf)
                h = 60 * ((bf - rf) / d + 2);
            else
                h = 60 * ((rf - gf) / d + 4);

            if (h < 0)
                h += 360;
        }

        private static Point P(Point c, double radius, double degrees)
        {
            double a = degrees * Math.PI / 180.0;
            return new Point(c.X + radius * Math.Sin(a), c.Y - radius * Math.Cos(a));
        }

        private static Geometry Wedge(Point c, double rin, double rout, double a0, double a1)
        {
            var g = new StreamGeometry();

            using (var ctx = g.Open())
            {
                ctx.BeginFigure(P(c, rout, a0), true, true);
                ctx.ArcTo(P(c, rout, a1), new Size(rout, rout), 0, false,
                    SweepDirection.Clockwise, true, false);
                ctx.LineTo(P(c, rin, a1), true, false);
                ctx.ArcTo(P(c, rin, a0), new Size(rin, rin), 0, false,
                    SweepDirection.Counterclockwise, true, false);
            }

            g.Freeze();
            return g;
        }

        private double OuterRadius()
        {
            return Math.Min(ActualWidth, ActualHeight) / 2 - 8;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;

            if (w <= 0 || h <= 0)
                return;

            double outer = OuterRadius();
            double thick = RingThickness;
            double inner = outer - thick;
            var c = new Point(w / 2, h / 2);

            if (cacheS != Saturation || cacheV != Value)
            {
                for (int i = 0; i < Segments; i++)
                {
                    var brush = new SolidColorBrush(
                        HsvToColor((i + 0.5) * 360.0 / Segments, Saturation, Value));
                    brush.Freeze();
                    brushes[i] = brush;
                }

                cacheS = Saturation;
                cacheV = Value;
            }

            double step = 360.0 / Segments;

            for (int i = 0; i < Segments; i++)
            {
                // pequena sobreposição para não aparecer emenda
                dc.DrawGeometry(
                    brushes[i], null,
                    Wedge(c, inner, outer, i * step - 0.3, (i + 1) * step + 0.3));
            }

            // Marcador da cor escolhida
            var marker = P(c, (outer + inner) / 2, Hue);
            var fill = new SolidColorBrush(HsvToColor(Hue, Saturation, Value));

            dc.DrawEllipse(
                null,
                new Pen(new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), 6),
                marker, thick / 2 + 3, thick / 2 + 3);

            dc.DrawEllipse(
                fill,
                new Pen(Brushes.White, 3),
                marker, thick / 2 + 1, thick / 2 + 1);
        }

        private void PickFrom(Point p)
        {
            double dx = p.X - ActualWidth / 2;
            double dy = p.Y - ActualHeight / 2;

            double hue = Math.Atan2(dx, -dy) * 180.0 / Math.PI;

            if (hue < 0)
                hue += 360;

            Hue = hue;
            HueChanged?.Invoke(hue);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);

            var p = e.GetPosition(this);
            double dx = p.X - ActualWidth / 2;
            double dy = p.Y - ActualHeight / 2;
            double dist = Math.Sqrt(dx * dx + dy * dy);

            double outer = OuterRadius();

            if (dist < outer - RingThickness - 12 || dist > outer + 14)
                return;

            dragging = true;
            CaptureMouse();
            PickFrom(p);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (dragging)
                PickFrom(e.GetPosition(this));
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);

            dragging = false;
            ReleaseMouseCapture();
        }
    }

    // Medidor em arco feito de traços. Fraction vai de 0 a 1.
    public class TickGauge : FrameworkElement
    {
        public static readonly DependencyProperty FractionProperty =
            DependencyProperty.Register(
                nameof(Fraction),
                typeof(double),
                typeof(TickGauge),
                new FrameworkPropertyMetadata(
                    0.0,
                    FrameworkPropertyMetadataOptions.AffectsRender));

        public double Fraction
        {
            get => (double)GetValue(FractionProperty);
            set => SetValue(FractionProperty, value);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth;
            double h = ActualHeight;

            if (w <= 0 || h <= 0)
                return;

            const int count = 41;
            const double sweep = 240;

            double radius = Math.Min(w / 2, h / 1.5) - 4;
            double cx = w / 2;
            double cy = (h - radius * 1.5) / 2 + radius;

            int active = (int)Math.Round(
                Math.Clamp(Fraction, 0, 1) * count);

            var offBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
            offBrush.Freeze();

            var offPen = new Pen(offBrush, 3)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            offPen.Freeze();

            for (int i = 0; i < count; i++)
            {
                double angle =
                    (-sweep / 2 + sweep * i / (count - 1)) * Math.PI / 180.0;

                double sin = Math.Sin(angle);
                double cos = Math.Cos(angle);

                bool on = i < active;
                double inner = radius * (on ? 0.76 : 0.82);

                Pen pen = offPen;

                if (on)
                {
                    // Do laranja claro ao laranja forte.
                    double t = (double)i / (count - 1);

                    var brush = new SolidColorBrush(Color.FromRgb(
                        255,
                        (byte)(155 - 65 * t),
                        (byte)(84 - 70 * t)));
                    brush.Freeze();

                    pen = new Pen(brush, 3)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round
                    };
                    pen.Freeze();
                }

                dc.DrawLine(
                    pen,
                    new Point(cx + inner * sin, cy - inner * cos),
                    new Point(cx + radius * sin, cy - radius * cos));
            }
        }
    }

    // Atualização centralizada dos dispositivos (padrão Visitor
    // usado pelo LibreHardwareMonitor).
    public class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer)
        {
            computer.Traverse(this);
        }

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();

            foreach (var subHardware in hardware.SubHardware)
            {
                subHardware.Accept(this);
            }
        }

        public void VisitSensor(ISensor sensor)
        {
        }

        public void VisitParameter(IParameter parameter)
        {
        }
    }
}
