using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace GetDataAutoAcceptance
{
    #region Formats / Converter
    public enum ValueFormat
    {
        Bool,
        UInt16,
        Int16,      
        UInt32,
        Int32,
        Hex,
        Ascii2
    }

    public sealed class ValueFormatterConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values is null || values.Length == 0) return string.Empty;

            var item = values.FirstOrDefault(v => v is WordCell) as WordCell;
            var list = values.FirstOrDefault(v => v is IList) as IList;

            ValueFormat format = ValueFormat.UInt16;
            foreach (var v in values)
            {
                if (v is ValueFormat vf) { format = vf; break; }
            }

            if (item == null) return string.Empty;
            if (list == null) return "(n/a)";

            if (IsBitDevice(item.Device))
            {
                return item.Value != 0 ? "*" : "-";
            }

            ushort w = item.Value;

            switch (format)
            {
                case ValueFormat.Bool:
                    return (w != 0).ToString();
                case ValueFormat.UInt16:
                    return w.ToString(culture);
                case ValueFormat.Int16:
                    return unchecked((short)w).ToString(culture);
                case ValueFormat.Hex:
                    return $"0x{w:X4}";
                case ValueFormat.Ascii2:
                {
                    char c1 = (char)(w & 0xFF);
                    char c2 = (char)((w >> 8) & 0xFF);
                    if (c1 == '\0' && c2 == '\0') return string.Empty;
                    if (char.IsControl(c1)) c1 = '.';
                    if (char.IsControl(c2)) c2 = '.';
                    if (c2 == '\0') return new string(new[] { c1 });
                    return new string(new[] { c1, c2 });
                }
                case ValueFormat.UInt32:
                case ValueFormat.Int32:
                {
                    int idx = IndexOf(list, item);
                    if (idx < 0 || idx + 1 >= list.Count) return "(n/a)";
                    if (list[idx + 1] is not WordCell next) return "(n/a)";
                    uint lo = w;
                    uint hi = ((WordCell)list[idx + 1]).Value;
                    uint combined = lo | (hi << 16);
                    return format == ValueFormat.UInt32 ? combined.ToString(culture) : unchecked((int)combined).ToString(culture);
                }
                default:
                    return w.ToString(culture);
            }
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
            => throw new NotSupportedException();

        private static int IndexOf(IList list, WordCell item)
        {
            for (int i = 0; i < list.Count; i++)
                if (ReferenceEquals(list[i], item)) return i;
            return -1;
        }

        private static bool IsBitDevice(DeviceCode device)
            => device is DeviceCode.M or DeviceCode.S or DeviceCode.SM or DeviceCode.X or DeviceCode.Y;
    }
    #endregion

    #region Logging Models
    public enum LogKind { Info, Error, Frame }
    public enum LogDirection { Send, Receive }

    public sealed class LogEntry
    {
        public DateTime Timestamp { get; init; } = DateTime.Now;
        public LogKind Kind { get; init; }
        public LogDirection? Direction { get; init; }
        public string Message { get; init; } = "";
        public byte[]? Raw { get; init; }
    }
    #endregion

    public partial class MainWindow : Window
    {
        #region Nested Set wrapper
        private sealed class RegisterSet
        {
            public ObservableCollection<WordCell> Items { get; } = new();
            public (DeviceCode device, int start, int length)? Layout;
            public CancellationTokenSource? PollCts;

            public ComboBox DeviceCombo = null!;
            public TextBox StartText = null!;
            public TextBox LengthText = null!;
            public TextBox IntervalText = null!;
            public ComboBox FormatCombo = null!;
            public Button ToggleButton = null!;
            public DataGrid Grid = null!;
        }
        #endregion

        private McProtocolClient? _client;
        private readonly RegisterSet[] _sets = new RegisterSet[3];
        private int _bitToggleBusy; // double click guard
        private readonly ObservableCollection<LogEntry> _logs = new();

        public MainWindow()
        {
            InitializeComponent();

            InitSet(0, DeviceCombo0, StartAddressText0, LengthText0, PollIntervalText0, FormatCombo0, ToggleAutoReadButton0, ReadGrid0);
            InitSet(1, DeviceCombo1, StartAddressText1, LengthText1, PollIntervalText1, FormatCombo1, ToggleAutoReadButton1, ReadGrid1);
            InitSet(2, DeviceCombo2, StartAddressText2, LengthText2, PollIntervalText2, FormatCombo2, ToggleAutoReadButton2, ReadGrid2);

            InitLog();
        }

        #region Init / Log
        private void InitLog()
        {
            if (LogGrid != null)
                LogGrid.ItemsSource = _logs;
        }
        #endregion

        #region UI Setup
        private void InitSet(int idx,
            ComboBox deviceCombo,
            TextBox start,
            TextBox length,
            TextBox interval,
            ComboBox formatCombo,
            Button toggleBtn,
            DataGrid grid)
        {
            var devices = new[]
            {
                new DeviceItem("D", DeviceCode.D),
                new DeviceItem("R", DeviceCode.R),
                new DeviceItem("W", DeviceCode.W),
                new DeviceItem("M", DeviceCode.M),
                new DeviceItem("S", DeviceCode.S),
                new DeviceItem("SM", DeviceCode.SM),
                new DeviceItem("X", DeviceCode.X),
                new DeviceItem("Y", DeviceCode.Y),
            };

            var set = new RegisterSet
            {
                DeviceCombo = deviceCombo,
                StartText = start,
                LengthText = length,
                IntervalText = interval,
                FormatCombo = formatCombo,
                ToggleButton = toggleBtn,
                Grid = grid
            };

            deviceCombo.ItemsSource = devices;
            deviceCombo.SelectedValuePath = "Code";
            deviceCombo.SelectedIndex = 0;

            formatCombo.SelectionChanged += FormatCombo_SelectionChanged;
            grid.ItemsSource = set.Items;

            _sets[idx] = set;
            EnforceFormatForDevice(idx);
            ApplyFilter(idx);
        }
        #endregion

        #region Lifecycle
        protected override void OnClosed(EventArgs e)
        {
            foreach (var s in _sets)
                s.PollCts?.Cancel();
            _client?.Dispose();
            base.OnClosed(e);
        }
        #endregion

        #region Format / Filter
        private void FormatCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            for (int i = 0; i < _sets.Length; i++)
            {
                if (_sets[i].FormatCombo == sender)
                {
                    EnforceFormatForDevice(i);
                    ApplyFilter(i);
                    _sets[i].Grid.Items.Refresh();
                    break;
                }
            }
        }

        private void EnforceFormatForDevice(int idx)
        {
            var set = _sets[idx];
            if (set.DeviceCombo.SelectedValue is not DeviceCode dc) return;
            bool isBit = IsBitDevice(dc);
            var current = set.FormatCombo.SelectedValue as ValueFormat? ?? ValueFormat.UInt16;

            if (isBit && current != ValueFormat.Bool)
                set.FormatCombo.SelectedValue = ValueFormat.Bool;
            else if (!isBit && current == ValueFormat.Bool)
                set.FormatCombo.SelectedValue = ValueFormat.UInt16;
        }

        private void ApplyFilter(int idx)
        {
            var set = _sets[idx];
            var vf = set.FormatCombo.SelectedValue as ValueFormat? ?? ValueFormat.UInt16;
            var view = CollectionViewSource.GetDefaultView(set.Items);
            if (view == null) return;

            if (vf is ValueFormat.UInt32 or ValueFormat.Int32 && !IsBitDeviceOfSet(idx))
                view.Filter = o => o is WordCell w && (w.Address % 2 == 0);
            else
                view.Filter = null;

            view.Refresh();
        }

        private bool IsBitDeviceOfSet(int idx)
        {
            if (_sets[idx].DeviceCombo.SelectedValue is not DeviceCode dc) return false;
            return IsBitDevice(dc);
        }

        private static bool IsBitDevice(DeviceCode device)
            => device is DeviceCode.M or DeviceCode.S or DeviceCode.SM or DeviceCode.X or DeviceCode.Y;
        #endregion

        #region Read Logic
        private async Task ReadOnceAsync(int idx)
        {
            if (_client is not { IsConnected: true })
                throw new InvalidOperationException("Not connected.");

            var set = _sets[idx];

            DeviceCode device;
            if (set.DeviceCombo.SelectedValue is DeviceCode d1)
                device = d1;
            else if (set.DeviceCombo.SelectedItem is DeviceItem di)
                device = di.Code;
            else
                throw new ArgumentException("Device not selected.");

            if (!TryParseDeviceAddress(device, set.StartText.Text, out var start))
                throw new ArgumentException("Invalid start address.");

            if (!int.TryParse(set.LengthText.Text.Trim(), out int length) || length <= 0 || length > 960)
                throw new ArgumentException("Length 1..960.");

            bool layoutChanged = set.Layout is null
                                 || set.Layout.Value.device != device
                                 || set.Layout.Value.start != start
                                 || set.Layout.Value.length != length;

            if (IsBitDevice(device))
            {
                var bits = await _client.ReadBitsAsync(device, start, length);
                if (layoutChanged || set.Items.Count != length)
                {
                    set.Layout = (device, start, length);
                    set.Items.Clear();
                    for (int i = 0; i < bits.Length; i++)
                        set.Items.Add(new WordCell { Device = device, Address = start + i, Value = (ushort)(bits[i] ? 1 : 0) });
                    EnforceFormatForDevice(idx);
                    ApplyFilter(idx);
                }
                else
                {
                    for (int i = 0; i < bits.Length; i++)
                        set.Items[i].Value = (ushort)(bits[i] ? 1 : 0);
                }
            }
            else
            {
                var data = await _client.ReadWordsAsync(device, start, length);
                if (layoutChanged || set.Items.Count != length)
                {
                    set.Layout = (device, start, length);
                    set.Items.Clear();
                    for (int i = 0; i < data.Length; i++)
                        set.Items.Add(new WordCell { Device = device, Address = start + i, Value = data[i] });
                    EnforceFormatForDevice(idx);
                    ApplyFilter(idx);
                }
                else
                {
                    for (int i = 0; i < data.Length; i++)
                        set.Items[i].Value = data[i];
                }
            }
        }
        #endregion

        #region Buttons / Connect / Auto
        private async void ReadButton_Click(object sender, RoutedEventArgs e)
        {
            try { await ReadOnceAsync(0); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
        }

        private async void ToggleAutoReadButton_OnClick(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe) return;
            int idx = Array.FindIndex(_sets, s => s.ToggleButton == fe);
            if (idx < 0) return;

            var set = _sets[idx];

            if (_client is not { IsConnected: true })
            {
                MessageBox.Show(this, "Not connected.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (set.PollCts is null)
            {
                if (!int.TryParse(set.IntervalText.Text.Trim(), out int interval) || interval < 50)
                {
                    MessageBox.Show(this, "Interval >= 50.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                set.PollCts = new CancellationTokenSource();
                set.ToggleButton.Content = "Stop";
                try
                {
                    while (!set.PollCts.IsCancellationRequested)
                    {
                        try { await ReadOnceAsync(idx); }
                        catch (Exception ex)
                        {
                            MessageBox.Show(this, $"Auto read stopped: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                            set.PollCts.Cancel();
                            break;
                        }
                        try { await Task.Delay(interval, set.PollCts.Token); }
                        catch (TaskCanceledException) { break; }
                    }
                }
                finally
                {
                    set.PollCts.Dispose();
                    set.PollCts = null;
                    set.ToggleButton.Content = "Start";
                }
            }
            else
            {
                set.PollCts.Cancel();
            }
        }

        private async void ConnectButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_client is { IsConnected: true })
                {
                    AddLog(LogKind.Info, "Disconnecting");
                    _client.Dispose();
                    _client = null;
                    StatusText.Text = "Disconnected";
                    ConnectButton.Content = "Connect";
                    AddLog(LogKind.Info, "Disconnected");
                    return;
                }

                var ip = IpText.Text.Trim();
                if (!int.TryParse(PortText.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ||
                    port <= 0 || port > 65535)
                    throw new ArgumentException("Invalid port.");

                _client = new McProtocolClient
                {
                    Logger = (k, d, m, raw) =>
                    {
                        AddLog(k, m + (raw != null ? " | " + BitConverter.ToString(raw).Replace("-", " ") : ""), d, raw);
                    }
                };

                await _client.ConnectAsync(ip, port);
                StatusText.Text = "Connected";
                ConnectButton.Content = "Disconnect";
                AddLog(LogKind.Info, $"Connected to {ip}:{port}");
            }
            catch (Exception ex)
            {
                StatusText.Text = "Disconnected";
                AddLog(LogKind.Error, "Connect failed: " + ex.Message);
                MessageBox.Show(this, $"Connect failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        #endregion

        #region Parsing Helpers
        private static bool TryParseDeviceAddress(DeviceCode device, string text, out int address)
        {
            address = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;

            text = text.Trim();
            bool defaultHex = device is DeviceCode.W or DeviceCode.X or DeviceCode.Y;

            NumberStyles style;
            string core = text;
            if (core.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                style = NumberStyles.AllowHexSpecifier;
                core = core[2..];
            }
            else if (core.EndsWith("h", StringComparison.OrdinalIgnoreCase))
            {
                style = NumberStyles.AllowHexSpecifier;
                core = core[..^1];
            }
            else
            {
                style = defaultHex ? NumberStyles.AllowHexSpecifier : NumberStyles.Integer;
            }

            if (!int.TryParse(core, style, CultureInfo.InvariantCulture, out address)) return false;
            return address >= 0 && address <= 0xFFFFFF;
        }
        #endregion

        #region Edit / Write Handlers
        private RegisterSet? FindSetOfItem(WordCell cell)
            => _sets.FirstOrDefault(s => s.Items.Contains(cell));

        private async void ReadGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
        {
            if (e.EditAction != DataGridEditAction.Commit) return;
            if (e.Row?.Item is not WordCell) return;
            if (e.Column is not DataGridTemplateColumn col) return;

            var header = col.Header?.ToString() ?? "";
            if (e.EditingElement is TextBox tb)
            {
                if (header.Contains("Change", StringComparison.OrdinalIgnoreCase) ||
                    header.Contains("Value Change", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    await CommitAndWriteValueChangeAsync(tb);
                }
                else if (header.Contains("String", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                    await CommitAndWriteStringChangeAsync(tb);
                }
            }
        }

        private async void ValueChangeTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && sender is TextBox tb)
            {
                e.Handled = true;
                await CommitAndWriteValueChangeAsync(tb);
            }
        }

        private async void ValueChangeTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is TextBox tb)
                await CommitAndWriteValueChangeAsync(tb);
        }

        private async Task CommitAndWriteValueChangeAsync(TextBox tb)
        {
            string input = tb.Text?.Trim() ?? "";
            if (string.IsNullOrEmpty(input)) return;
            if (tb.DataContext is not WordCell cell) return;
            var set = FindSetOfItem(cell);
            if (set == null) return;

            set.PollCts?.Cancel();

            if (_client is not { IsConnected: true })
            {
                MessageBox.Show(this, "Not connected.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (set.DeviceCombo.SelectedValue is not DeviceCode device)
            {
                MessageBox.Show(this, "Select device.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            EnforceFormatForDevice(Array.IndexOf(_sets, set));
            var fmt = set.FormatCombo.SelectedValue as ValueFormat? ?? ValueFormat.UInt16;

            try
            {
                if (IsBitDevice(device))
                {
                    if (!TryParseBit(input, out bool bit, out string? berr))
                        throw new ArgumentException(berr ?? "Invalid bit.");
                    await _client!.WriteBitsAsync(device, cell.Address, new[] { bit });
                    cell.Value = (ushort)(bit ? 1 : 0);
                }
                else
                {
                    if (!TryParseInputToWords(input, fmt, out var words, out var err))
                        throw new ArgumentException(err);

                    await _client!.WriteWordsAsync(device, cell.Address, words);
                    if (words.Length == 1)
                        cell.Value = words[0];
                    else if (words.Length == 2)
                    {
                        cell.Value = words[0];
                        int idx = set.Items.IndexOf(cell);
                        if (idx >= 0 && idx + 1 < set.Items.Count)
                            set.Items[idx + 1].Value = words[1];
                    }
                }

                set.Grid.CommitEdit(DataGridEditingUnit.Cell, true);
                set.Grid.CommitEdit(DataGridEditingUnit.Row, true);
            }
            catch (Exception ex)
            {
                AddLog(LogKind.Error, "Write failed: " + ex.Message);
                MessageBox.Show(this, $"Write failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void StringChangeTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && sender is TextBox tb)
            {
                e.Handled = true;
                await CommitAndWriteStringChangeAsync(tb);
            }
        }

        private async void StringChangeTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is TextBox tb)
                await CommitAndWriteStringChangeAsync(tb);
        }

        private async Task CommitAndWriteStringChangeAsync(TextBox tb)
        {
            string input = tb.Text ?? "";
            if (tb.DataContext is not WordCell cell) return;
            if (input.Length == 0) return;

            var set = FindSetOfItem(cell);
            if (set == null) return;
            set.PollCts?.Cancel();

            if (_client is not { IsConnected: true })
            {
                MessageBox.Show(this, "Not connected.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (set.DeviceCombo.SelectedValue is not DeviceCode device)
            {
                MessageBox.Show(this, "Select device.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (IsBitDevice(device))
            {
                MessageBox.Show(this, "Bit device not string-editable.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                int startIndex = set.Items.IndexOf(cell);
                if (startIndex < 0) return;

                int availableWords = 0;
                for (int i = startIndex; i < set.Items.Count; i++)
                {
                    if (set.Items[i].Device != device) break;
                    if (i > startIndex && set.Items[i].Address != set.Items[i - 1].Address + 1) break;
                    availableWords++;
                }

                int neededWords = (input.Length + 1) / 2;
                int wordsToWrite = Math.Min(availableWords, neededWords);
                if (wordsToWrite == 0)
                {
                    MessageBox.Show(this, "No contiguous words.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var words = new ushort[wordsToWrite];
                for (int i = 0; i < wordsToWrite; i++)
                {
                    char c1 = (2 * i < input.Length) ? input[2 * i] : '\0';
                    char c2 = (2 * i + 1 < input.Length) ? input[2 * i + 1] : '\0';
                    words[i] = (ushort)((byte)c1 | ((ushort)(byte)c2 << 8));
                }

                await _client!.WriteWordsAsync(device, cell.Address, words);
                for (int i = 0; i < words.Length; i++)
                    set.Items[startIndex + i].Value = words[i];

                if (neededWords > availableWords)
                {
                    int writtenChars = availableWords * 2;
                    MessageBox.Show(this, $"Truncated: wrote {writtenChars} chars.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                }

                set.Grid.CommitEdit(DataGridEditingUnit.Cell, true);
                set.Grid.CommitEdit(DataGridEditingUnit.Row, true);
            }
            catch (Exception ex)
            {
                AddLog(LogKind.Error, "Write failed: " + ex.Message);
                MessageBox.Show(this, $"Write failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        #endregion

        #region Cell Interaction
        private void ValueChangeCell_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not DataGridCell cell) return;
            if (cell.IsEditing || cell.IsReadOnly) return;

            if (cell.DataContext is WordCell wc)
                FindSetOfItem(wc)?.PollCts?.Cancel();

            cell.Focus();
            var grid = FindParent<DataGrid>(cell);
            grid?.BeginEdit();
            e.Handled = true;
        }

        private void StringChangeCell_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
            => ValueChangeCell_PreviewMouseLeftButtonDown(sender, e);

        private async void ValueCell_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not DataGridCell cell) return;
            if (cell.DataContext is not WordCell item) return;

            var set = FindSetOfItem(item);
            if (set == null) return;
            if (!IsBitDevice(item.Device)) return;

            if (_client is not { IsConnected: true })
            {
                MessageBox.Show(this, "Not connected.", "Warning", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (Interlocked.CompareExchange(ref _bitToggleBusy, 1, 0) != 0)
            {
                e.Handled = true;
                return;
            }

            try
            {
                bool oldBit = item.Value != 0;
                bool newBit = !oldBit;
                item.Value = (ushort)(newBit ? 1 : 0);

                try
                {
                    await _client!.WriteBitsAsync(item.Device, item.Address, new[] { newBit });
                }
                catch
                {
                    item.Value = (ushort)(oldBit ? 1 : 0);
                    throw;
                }

                if (set.PollCts is null)
                {
                    try
                    {
                        int idx = Array.IndexOf(_sets, set);
                        if (idx >= 0) await ReadOnceAsync(idx);
                    }
                    catch { }
                }

                e.Handled = true;
            }
            catch (Exception ex)
            {
                AddLog(LogKind.Error, "Bit toggle failed: " + ex.Message);
                MessageBox.Show(this, $"Write failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                Interlocked.Exchange(ref _bitToggleBusy, 0);
            }
        }
        #endregion

        #region Parse Helpers
        private static bool TryParseInputToWords(string input, ValueFormat format, out ushort[] words, out string error)
        {
            words = Array.Empty<ushort>();
            error = "";

            try
            {
                switch (format)
                {
                    case ValueFormat.UInt16:
                        if (!TryParseNumber(input, true, out long u16) || u16 < 0 || u16 > 0xFFFF) { error = "UInt16 0..65535"; return false; }
                        words = new[] { (ushort)u16 }; return true;
                    case ValueFormat.Int16:
                        if (!long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i16) || i16 < short.MinValue || i16 > short.MaxValue) { error = "Int16 range"; return false; }
                        words = new[] { unchecked((ushort)(short)i16) }; return true;
                    case ValueFormat.Hex:
                        if (!TryParseNumber(input, true, out long hx) || hx < 0 || hx > 0xFFFF) { error = "Hex/UInt16 range"; return false; }
                        words = new[] { (ushort)hx }; return true;
                    case ValueFormat.Ascii2:
                        if (input.Length == 0) { error = "Need 1-2 chars"; return false; }
                        char c1 = input[0];
                        char c2 = input.Length >= 2 ? input[1] : '\0';
                        words = new[] { (ushort)((byte)c1 | ((ushort)(byte)c2 << 8)) }; return true;
                    case ValueFormat.UInt32:
                        if (!TryParseNumber(input, true, out long u32) || u32 < 0 || u32 > 0xFFFFFFFFL) { error = "UInt32 range"; return false; }
                        uint uu = (uint)u32;
                        words = new[] { (ushort)(uu & 0xFFFF), (ushort)((uu >> 16) & 0xFFFF) }; return true;
                    case ValueFormat.Int32:
                        if (!long.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i32) || i32 < int.MinValue || i32 > int.MaxValue) { error = "Int32 range"; return false; }
                        uint ui = unchecked((uint)(int)i32);
                        words = new[] { (ushort)(ui & 0xFFFF), (ushort)((ui >> 16) & 0xFFFF) }; return true;
                    default:
                        error = "Unsupported"; return false;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool TryParseBit(string input, out bool bit, out string? error)
        {
            error = null;
            bit = false;
            var s = (input ?? "").Trim().ToLowerInvariant();
            if (s is "*" or "1" or "true" or "on" or "high" or "hi") { bit = true; return true; }
            if (s is "-" or "0" or "false" or "off" or "low" or "lo") { bit = false; return true; }
            error = "Use */- or 1/0 or true/false";
            return false;
        }

        private static bool TryParseNumber(string text, bool allowHex, out long value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();
            if (allowHex && (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || s.EndsWith("h", StringComparison.OrdinalIgnoreCase)))
            {
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
                if (s.EndsWith("h", StringComparison.OrdinalIgnoreCase)) s = s[..^1];
                return long.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
            }
            return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
        #endregion

        #region Visual Tree Helpers
        private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
        {
            var p = VisualTreeHelper.GetParent(child);
            while (p is not null && p is not T)
                p = VisualTreeHelper.GetParent(p);
            return p as T;
        }

        private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int c = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < c; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) return t;
                var nested = FindChild<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }
        #endregion

        #region Log Methods / Events
        private void AddLog(LogKind kind, string msg, LogDirection? dir = null, byte[]? raw = null)
        {
            Dispatcher.Invoke(() =>
            {
                _logs.Add(new LogEntry
                {
                    Timestamp = DateTime.Now,
                    Kind = kind,
                    Direction = dir,
                    Message = msg,
                    Raw = raw
                });

                if (AutoScrollLogCheck?.IsChecked == true)
                {
                    if (LogGrid.Items.Count > 0)
                        LogGrid.ScrollIntoView(LogGrid.Items[LogGrid.Items.Count - 1]);
                }
            });
        }

        private void OpenLogButton_Click(object sender, RoutedEventArgs e)
        {
            MainTabs.SelectedIndex = 1;
        }

        private void ClearLogButton_Click(object sender, RoutedEventArgs e)
        {
            _logs.Clear();
        }

        private void LogGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (LogGrid.SelectedItem is LogEntry le)
            {
                Clipboard.SetText(le.Message);
                AddLog(LogKind.Info, "Copied log line to clipboard");
            }
        }
        #endregion
    }

    #region Data Models
    public sealed class WordCell : INotifyPropertyChanged
    {
        public DeviceCode Device { get; set; }
        public int Address { get; set; }

        private ushort _value;
        public ushort Value
        {
            get => _value;
            set
            {
                if (_value == value) return;
                _value = value;
                OnPropertyChanged(nameof(Value));
                OnPropertyChanged(nameof(Ascii2Display));
            }
        }

        public string AddressDisplay => $"{DevicePrefix}{Address}";
        public string Ascii2Display
        {
            get
            {
                char c1 = (char)(Value & 0xFF);
                char c2 = (char)((Value >> 8) & 0xFF);
                if (char.IsControl(c1)) c1 = '.';
                if (char.IsControl(c2)) c2 = '.';
                return new string(new[] { c1, c2 });
            }
        }

        private string DevicePrefix => Device switch
        {
            DeviceCode.D => "D",
            DeviceCode.R => "R",
            DeviceCode.W => "W",
            DeviceCode.M => "M",
            DeviceCode.S => "S",
            DeviceCode.SM => "SM",
            DeviceCode.X => "X",
            DeviceCode.Y => "Y",
            _ => ""
        };

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string name)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed record DeviceItem(string Name, DeviceCode Code);

    public enum DeviceCode : byte
    {
        D = 0xA8,
        R = 0xAF,
        W = 0xB4,
        M = 0x90,
        S = 0x98,
        SM = 0x91,
        X = 0x9C,
        Y = 0x9D,
    }
    #endregion

    #region MC Protocol Client
    public sealed class McProtocolClient : IDisposable
    {
        private TcpClient? _tcp;
        private NetworkStream? _stream;
        private readonly SemaphoreSlim _ioLock = new(1, 1);

        public bool IsConnected => _tcp?.Connected == true;
        public TimeSpan OperationTimeout { get; set; } = TimeSpan.FromSeconds(5);

        public Action<LogKind, LogDirection?, string, byte[]?>? Logger;

        public async Task ConnectAsync(string host, int port)
        {
            Dispose();
            _tcp = new TcpClient { NoDelay = true };
            await _tcp.ConnectAsync(host, port);
            _stream = _tcp.GetStream();
            _stream.ReadTimeout = 5000;
            _stream.WriteTimeout = 5000;
        }

        public void Dispose()
        {
            try { _stream?.Dispose(); } catch { }
            try { _tcp?.Close(); } catch { }
            _stream = null;
            _tcp = null;
        }

        public async Task<ushort[]> ReadWordsAsync(DeviceCode device, int address, int points)
        {
            await _ioLock.WaitAsync();
            try
            {
                if (_stream is null) throw new InvalidOperationException("Not connected.");
                if (address < 0 || address > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(address));

                var payload = new byte[2 + 2 + 2 + 3 + 1 + 2];
                int o = 0;
                WriteUInt16LE(payload, o, 0x0010); o += 2;
                WriteUInt16LE(payload, o, 0x0401); o += 2;
                WriteUInt16LE(payload, o, 0x0000); o += 2;
                payload[o++] = (byte)(address & 0xFF);
                payload[o++] = (byte)((address >> 8) & 0xFF);
                payload[o++] = (byte)((address >> 16) & 0xFF);
                payload[o++] = (byte)device;
                WriteUInt16LE(payload, o, checked((ushort)points)); o += 2;

                var frame = Build3EFrame(payload);
                Logger?.Invoke(LogKind.Frame, LogDirection.Send, $"ReadWords {device} {address} pts={points}", frame);
                await _stream.WriteAsync(frame, 0, frame.Length).WaitAsync(OperationTimeout);

                var resp = await Read3EResponseAsync(_stream, OperationTimeout);
                Logger?.Invoke(LogKind.Frame, LogDirection.Receive, $"ReadWords RESP {device} bytes={resp.Length}", resp);

                var completion = ReadUInt16LE(resp, 0);
                if (completion != 0)
                {
                    Logger?.Invoke(LogKind.Error, null, $"PLC error 0x{completion:X4}", null);
                    throw new InvalidOperationException($"PLC error: 0x{completion:X4}");
                }

                int dataLen = resp.Length - 2;
                if (dataLen != points * 2) throw new InvalidOperationException("Unexpected word length.");

                var result = new ushort[points];
                for (int i = 0; i < points; i++)
                    result[i] = ReadUInt16LE(resp, 2 + i * 2);
                return result;
            }
            finally { _ioLock.Release(); }
        }

        public async Task<bool[]> ReadBitsAsync(DeviceCode device, int address, int points)
        {
            await _ioLock.WaitAsync();
            try
            {
                if (_stream is null) throw new InvalidOperationException("Not connected.");
                if (address < 0 || address > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(address));
                if (points <= 0) throw new ArgumentOutOfRangeException(nameof(points));

                var payload = new byte[2 + 2 + 2 + 3 + 1 + 2];
                int o = 0;
                WriteUInt16LE(payload, o, 0x0010); o += 2;
                WriteUInt16LE(payload, o, 0x0401); o += 2;
                WriteUInt16LE(payload, o, 0x0001); o += 2;
                payload[o++] = (byte)(address & 0xFF);
                payload[o++] = (byte)((address >> 8) & 0xFF);
                payload[o++] = (byte)((address >> 16) & 0xFF);
                payload[o++] = (byte)device;
                WriteUInt16LE(payload, o, checked((ushort)points)); o += 2;

                var frame = Build3EFrame(payload);
                Logger?.Invoke(LogKind.Frame, LogDirection.Send, $"ReadBits {device} {address} pts={points}", frame);
                await _stream.WriteAsync(frame, 0, frame.Length).WaitAsync(OperationTimeout);
                var resp = await Read3EResponseAsync(_stream, OperationTimeout);
                Logger?.Invoke(LogKind.Frame, LogDirection.Receive, $"ReadBits RESP {device} bytes={resp.Length}", resp);

                var completion = ReadUInt16LE(resp, 0);
                if (completion != 0)
                {
                    Logger?.Invoke(LogKind.Error, null, $"PLC error 0x{completion:X4}", null);
                    throw new InvalidOperationException($"PLC error: 0x{completion:X4}");
                }

                int dataLen = resp.Length - 2;
                if (dataLen <= 0) throw new InvalidOperationException("Empty bit response.");

                var data = new bool[points];

                if (dataLen == points)
                {
                    for (int i = 0; i < points; i++)
                        data[i] = resp[2 + i] != 0;
                    return data;
                }

                if (dataLen * 2 == points || LooksLikeNibbleEncoded(resp, 2, dataLen))
                {
                    int idx = 0;
                    for (int b = 0; b < dataLen && idx < points; b++)
                    {
                        byte vb = resp[2 + b];
                        int hi = (vb >> 4) & 0x0F;
                        int lo = vb & 0x0F;
                        if (idx < points) data[idx++] = (hi & 0x01) != 0;
                        if (idx < points) data[idx++] = (lo & 0x01) != 0;
                    }
                    return data;
                }

                if (dataLen * 8 >= points)
                {
                    int idx = 0;
                    for (int b = 0; b < dataLen && idx < points; b++)
                    {
                        byte vb = resp[2 + b];
                        for (int bit = 0; bit < 8 && idx < points; bit++, idx++)
                            data[idx] = ((vb >> bit) & 0x01) != 0;
                    }
                    return data;
                }

                throw new InvalidOperationException("Unsupported bit packing.");
            }
            finally { _ioLock.Release(); }
        }

        public async Task WriteWordsAsync(DeviceCode device, int address, ushort[] values)
        {
            await _ioLock.WaitAsync();
            try
            {
                if (_stream is null) throw new InvalidOperationException("Not connected.");
                if (values.Length == 0) return;
                if (address < 0 || address > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(address));

                var payload = new byte[2 + 2 + 2 + 3 + 1 + 2 + values.Length * 2];
                int o = 0;
                WriteUInt16LE(payload, o, 0x0010); o += 2;
                WriteUInt16LE(payload, o, 0x1401); o += 2;
                WriteUInt16LE(payload, o, 0x0000); o += 2;
                payload[o++] = (byte)(address & 0xFF);
                payload[o++] = (byte)((address >> 8) & 0xFF);
                payload[o++] = (byte)((address >> 16) & 0xFF);
                payload[o++] = (byte)device;
                WriteUInt16LE(payload, o, checked((ushort)values.Length)); o += 2;
                foreach (var v in values) { WriteUInt16LE(payload, o, v); o += 2; }

                var frame = Build3EFrame(payload);
                Logger?.Invoke(LogKind.Frame, LogDirection.Send, $"WriteWords {device} {address} count={values.Length}", frame);
                await _stream.WriteAsync(frame, 0, frame.Length).WaitAsync(OperationTimeout);
                var resp = await Read3EResponseAsync(_stream, OperationTimeout);
                Logger?.Invoke(LogKind.Frame, LogDirection.Receive, $"WriteWords RESP {device} bytes={resp.Length}", resp);
                var completion = ReadUInt16LE(resp, 0);
                if (completion != 0)
                {
                    Logger?.Invoke(LogKind.Error, null, $"PLC error 0x{completion:X4}", null);
                    throw new InvalidOperationException($"PLC error: 0x{completion:X4}");
                }
            }
            finally { _ioLock.Release(); }
        }

        public async Task WriteBitsAsync(DeviceCode device, int address, bool[] values)
        {
            await _ioLock.WaitAsync();
            try
            {
                if (_stream is null) throw new InvalidOperationException("Not connected.");
                if (values.Length == 0) return;
                if (address < 0 || address > 0xFFFFFF) throw new ArgumentOutOfRangeException(nameof(address));

                int packedBytes = (values.Length + 1) / 2;
                var bitData = new byte[packedBytes];
                for (int i = 0; i < values.Length; i += 2)
                {
                    bool b1 = values[i];
                    bool b2 = (i + 1 < values.Length) && values[i + 1];
                    byte hi = (byte)(b1 ? 0x10 : 0x00);
                    byte lo = (byte)(b2 ? 0x01 : 0x00);
                    bitData[i / 2] = (byte)(hi | lo);
                }

                var payload = new byte[2 + 2 + 2 + 3 + 1 + 2 + bitData.Length];
                int o = 0;
                WriteUInt16LE(payload, o, 0x0010); o += 2;
                WriteUInt16LE(payload, o, 0x1401); o += 2;
                WriteUInt16LE(payload, o, 0x0001); o += 2;
                payload[o++] = (byte)(address & 0xFF);
                payload[o++] = (byte)((address >> 8) & 0xFF);
                payload[o++] = (byte)((address >> 16) & 0xFF);
                payload[o++] = (byte)device;
                WriteUInt16LE(payload, o, checked((ushort)values.Length)); o += 2;
                Buffer.BlockCopy(bitData, 0, payload, o, bitData.Length); o += bitData.Length;

                var frame = Build3EFrame(payload);
                Logger?.Invoke(LogKind.Frame, LogDirection.Send, $"WriteBits {device} {address} bits={values.Length}", frame);
                await _stream.WriteAsync(frame, 0, frame.Length).WaitAsync(OperationTimeout);
                var resp = await Read3EResponseAsync(_stream, OperationTimeout);
                Logger?.Invoke(LogKind.Frame, LogDirection.Receive, $"WriteBits RESP {device} bytes={resp.Length}", resp);
                var completion = ReadUInt16LE(resp, 0);
                if (completion != 0)
                {
                    Logger?.Invoke(LogKind.Error, null, $"PLC error 0x{completion:X4}", null);
                    throw new InvalidOperationException($"PLC error: 0x{completion:X4}");
                }
            }
            finally { _ioLock.Release(); }
        }

        private static async Task<byte[]> Read3EResponseAsync(NetworkStream stream, TimeSpan timeout)
        {
            var header = await ReadExactAsync(stream, 9, timeout);
            if (header[0] != 0xD0 || header[1] != 0x00)
            {
                throw new InvalidOperationException(
                    $"Invalid subheader. Header={BitConverter.ToString(header)}");
            }
            ushort len = (ushort)(header[7] | (header[8] << 8));
            if (len < 2) throw new InvalidOperationException("Bad length.");
            return await ReadExactAsync(stream, len, timeout);
        }

        private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int length, TimeSpan timeout)
        {
            var buf = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = await stream.ReadAsync(buf.AsMemory(read, length - read)).AsTask().WaitAsync(timeout);
                if (n == 0) throw new InvalidOperationException("Remote closed.");
                read += n;
            }
            return buf;
        }

        private static void WriteUInt16LE(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)(value >> 8);
        }

        private static ushort ReadUInt16LE(byte[] buffer, int offset)
            => (ushort)(buffer[offset] | (buffer[offset + 1] << 8));

        private static bool LooksLikeNibbleEncoded(byte[] buf, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                byte b = buf[offset + i];
                if ((b & 0xEE) != 0) return false;
            }
            return true;
        }

        private static byte[] Build3EFrame(byte[] payload)
        {
            // 3E Binary Frame:
            // [SubHdr(2)=50 00] [Network(1)=00] [PCNo(1)=FF] [IONo(2)=FF 03] [Station(1)=00]
            // [Length(2)=payload length little endian] [Payload...]
            var frame = new byte[2 + 1 + 1 + 2 + 1 + 2 + payload.Length];
            int i = 0;
            frame[i++] = 0x50; frame[i++] = 0x00;
            frame[i++] = 0x00;
            frame[i++] = 0xFF;
            frame[i++] = 0xFF; frame[i++] = 0x03;
            frame[i++] = 0x00;
            WriteUInt16LE(frame, i, checked((ushort)payload.Length)); i += 2;
            Buffer.BlockCopy(payload, 0, frame, i, payload.Length);
            return frame;
        }
    }
    #endregion
}