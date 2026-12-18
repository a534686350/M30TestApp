using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using M30TestApp.Core.Common;
using M30TestApp.Core.Config;
using M30TestApp.Wpf.ViewModels;

namespace M30TestApp.Wpf.Views;

/// <summary>
/// 「生产管理 → 工位表」页面（2026-12-18 把配置中心里的工位整节合并进来）：
/// 扫码录入 / 工位明细电子表格 / 工位数量 / 布局参数 / 批次编号都在这一页，
/// 系统配置里不再出现工位。数据全部来自 ConfigViewModel（同一份）。
/// </summary>
public partial class SlotsView : UserControl
{
    private bool _syncingFromSheet;
    private DateTime _lastApply = DateTime.MinValue;
    private int _scanSlotIndex;
    private bool _scanPositionInitialized;

    private static readonly Brush StatusOkBrush = new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A));
    private static readonly Brush StatusWarnBrush = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));

    public SlotsView()
    {
        InitializeComponent();
        SlotSheet.RowsChanged += OnSheetRowsChanged;
        DataContextChanged += (_, _) => Hook();
        Loaded += (_, _) =>
        {
            Hook();
            if (!_scanPositionInitialized)
            {
                _scanPositionInitialized = true;
                ResetScanSlot();
                return;
            }
            var count = Config?.Slots.Count ?? 0;
            if (count == 0) _scanSlotIndex = 0;
            else if (_scanSlotIndex >= count) _scanSlotIndex = count - 1;
            UpdateScanStatusLabels();
        };
    }

    private SlotsViewModel? Page => DataContext as SlotsViewModel;
    private ConfigViewModel? Config => Page?.Config;
    private IReadOnlyList<SlotEntry> SlotList => Config?.Slots ?? (IReadOnlyList<SlotEntry>)Array.Empty<SlotEntry>();

    private void Hook()
    {
        if (Page is not { } page) return;
        page.Config.Slots.CollectionChanged -= OnSlotsChanged;
        page.Config.Slots.CollectionChanged += OnSlotsChanged;
        PushSlotsToSheet();
    }

    private void OnSlotsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => PushSlotsToSheet();

    /// <summary>把 Config.Slots 灌进电子表格（不触发回写）。</summary>
    private void PushSlotsToSheet()
    {
        if (Config is not { } vm) return;
        _syncingFromSheet = true;
        try
        {
            SlotSheet.LoadSlots(vm.Slots.ToList());
        }
        finally
        {
            _syncingFromSheet = false;
        }
        UpdateScanStatusLabels();
    }

    /// <summary>表格改完 → 按工位号回写 SlotEntry 并落盘。</summary>
    private void OnSheetRowsChanged(object? sender, IReadOnlyList<SlotSheetRow> rows)
    {
        if (_syncingFromSheet) return;
        if (Config is not { } vm) return;
        if (rows.Count == 0) return;

        var slots = vm.Slots;
        if (slots.Count == 0) return;

        // 读回全空说明表格没加载好，不能拿去覆盖内存数据
        if (rows.All(r => string.IsNullOrWhiteSpace(r.serialNo)
                          && string.IsNullOrWhiteSpace(r.board)
                          && string.IsNullOrWhiteSpace(r.channel)))
        {
            AppLog.Warn("UI", "工位表读回全空，已忽略本次回写");
            return;
        }

        // 明显错位保护：序列号变成工位号（Slot1/Slot2…）说明表格列被拖乱了，拒绝回写。
        if (rows.Any(r => r.serialNo.StartsWith("Slot", StringComparison.Ordinal)
                          && r.serialNo.Length > 4 && char.IsDigit(r.serialNo[4])))
        {
            AppLog.Warn("UI", "工位表序列号疑似错位（值为工位号），已忽略本次回写");
            return;
        }

        // 大面积清空保护：粘贴一个空单元格到 19 行会把序列号整片抹掉（老板踩过）。
        var emptyNow = rows.Count(r => string.IsNullOrWhiteSpace(r.serialNo));
        var emptyBefore = slots.Count(s => string.IsNullOrWhiteSpace(s.SerialNo));
        if (emptyNow > emptyBefore + 3)
        {
            AppLog.Warn("UI", $"序列号被大面积清空（{emptyBefore} → {emptyNow} 个空），已拒绝回写");
            PushSlotsToSheet();
            vm.StatusMessage = "检测到序列号被大面积清空，已撤销（要清空请逐行删）";
            return;
        }

        var bySlot = new Dictionary<string, SlotEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in slots)
            if (!string.IsNullOrWhiteSpace(s.Slot)) bySlot[s.Slot] = s;

        var changed = 0;
        foreach (var src in rows)
        {
            if (string.IsNullOrWhiteSpace(src.slot)) continue;
            if (!bySlot.TryGetValue(src.slot, out var dst)) continue;

            if (dst.SerialNo != src.serialNo) { dst.SerialNo = src.serialNo; changed++; }
            if (dst.PositionX != src.positionX) { dst.PositionX = src.positionX; changed++; }
            if (dst.PositionY != src.positionY) { dst.PositionY = src.positionY; changed++; }
            if (dst.Board != src.board) { dst.Board = src.board; changed++; }
            if (dst.BoardSlotNo != src.boardSlotNo) { dst.BoardSlotNo = src.boardSlotNo; changed++; }
            if (dst.Fixture != src.fixture) { dst.Fixture = src.fixture; changed++; }
            if (dst.FixtureSlotNo != src.fixtureSlotNo) { dst.FixtureSlotNo = src.fixtureSlotNo; changed++; }
            if (dst.Valve != src.valve) { dst.Valve = src.valve; changed++; }
            if (dst.ValveAddr != src.valveAddr) { dst.ValveAddr = src.valveAddr; changed++; }
            if (dst.PressureController != src.pressureController) { dst.PressureController = src.pressureController; changed++; }
            if (dst.Dmm != src.dmm) { dst.Dmm = src.dmm; changed++; }
            if (dst.Channel != src.channel) { dst.Channel = src.channel; changed++; }
            if (dst.Layer != src.layer) { dst.Layer = src.layer; changed++; }
        }

        if (changed == 0) return;

        vm.PersistSlotsAfterEdit();
        vm.StatusMessage = $"已保存 {changed} 处修改";
        UpdateScanStatusLabels();
        AppLog.Info("UI", $"工位表改动已保存（{changed} 处）");
    }

    private void OpenSlotsWindow_Click(object sender, RoutedEventArgs e)
    {
        if (Config is not { } vm) return;

        var owner = Window.GetWindow(this);
        if (owner is null) return;

        var window = new SlotsWindow(vm);
        window.Closed += (_, _) =>
        {
            // 独立窗口里改完的序列号不会触发 CollectionChanged（改的是属性），
            // 关窗后必须重新灌一次，否则这边看到的还是旧值。
            PushSlotsToSheet();
            if (!owner.IsLoaded) return;
            owner.Show();
            owner.Activate();
        };

        owner.Hide();
        window.Show();
        window.Activate();
    }

    private void ResetScanSlot()
    {
        _scanSlotIndex = 0;
        UpdateScanStatusLabels();
    }

    /// <summary>更新「下一工位」徽标与「已扫/共」进度。</summary>
    private void UpdateScanStatusLabels()
    {
        var list = SlotList;
        var total = list.Count;
        var scanned = 0;
        for (var i = 0; i < total; i++)
            if (!string.IsNullOrEmpty(list[i].SerialNo)) scanned++;

        ScanProgressLabel.Text = total == 0 ? "" : $"已扫 {scanned} / 共 {total}";

        var nextIndex = total == 0 ? -1 : Math.Min(_scanSlotIndex, total - 1);
        for (var i = 0; i < total; i++)
            list[i].IsNext = i == nextIndex;

        if (total == 0) ScanSlotLabel.Text = "-";
        else if (_scanSlotIndex >= total) ScanSlotLabel.Text = "已完成";
        else ScanSlotLabel.Text = list[_scanSlotIndex].Slot;
    }

    private void OnBarcodeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter || e.Key == Key.Return)
        {
            ApplyBarcode();
            e.Handled = true;
        }
    }

    private void OnBarcodeTextChanged(object sender, TextChangedEventArgs e)
    {
        var tb = (TextBox)sender;
        var txt = tb.Text;
        if (txt.Contains('\r') || txt.Contains('\n'))
        {
            tb.Text = txt.Replace("\r", "").Replace("\n", "");
            tb.CaretIndex = tb.Text.Length;
            ApplyBarcode();
        }
    }

    private void OnBarcodeConfirm(object sender, RoutedEventArgs e) => ApplyBarcode();

    /// <summary>
    /// 「清空」：清除全部已录入的序列号并回到第 1 行，清空前二次确认。
    /// </summary>
    private void OnScanResetClick(object sender, RoutedEventArgs e)
    {
        if (Config is not { } vm) return;

        var total = vm.Slots.Count;
        var scanned = vm.Slots.Count(s => !string.IsNullOrEmpty(s.SerialNo));

        if (scanned == 0)
        {
            ResetScanSlot();
            ScanStatusText.Text = total == 0 ? "没有工位" : "没有已录入的序列号，已回到第 1 行";
            ScanStatusText.Foreground = StatusOkBrush;
            BarcodeInput.Clear();
            BarcodeInput.Focus();
            return;
        }

        var result = AppDialog.Show(
            $"将清除已录入的 {scanned} 个序列号（共 {total} 个工位），并回到第 1 行。\n\n" +
            "此操作不可撤销，确定清空吗？",
            "清空序列号",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
        {
            BarcodeInput.Focus();
            return;
        }

        foreach (var slot in vm.Slots)
            slot.SerialNo = "";

        // 只清内存不够：必须落盘 + 重新灌进电子表格，否则表格看着「没反应」。
        vm.PersistSlotsAfterEdit();
        ResetScanSlot();
        PushSlotsToSheet();
        vm.StatusMessage = $"已清空 {scanned} 个序列号并保存";
        ScanStatusText.Text = $"已清空 {scanned} 个序列号，回到第 1 行";
        ScanStatusText.Foreground = StatusOkBrush;
        BarcodeInput.Clear();
        BarcodeInput.Focus();
    }

    private void ApplyBarcode()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastApply).TotalMilliseconds < 50) return;

        var barcode = BarcodeInput.Text.Trim();
        if (string.IsNullOrEmpty(barcode)) return;
        _lastApply = now;

        if (Config is not { } vm) return;

        if (_scanSlotIndex >= vm.Slots.Count)
            vm.EnsureSlotCount(_scanSlotIndex + 1);

        _scanSlotIndex = Math.Clamp(_scanSlotIndex, 0, Math.Max(0, vm.Slots.Count - 1));
        if (vm.Slots.Count == 0) return;
        var slot = vm.Slots[_scanSlotIndex];

        var duplicateOf = "";
        for (var i = 0; i < vm.Slots.Count; i++)
        {
            if (i == _scanSlotIndex) continue;
            if (string.Equals(vm.Slots[i].SerialNo, barcode, StringComparison.OrdinalIgnoreCase))
            {
                duplicateOf = vm.Slots[i].Slot;
                break;
            }
        }

        slot.SerialNo = barcode;
        vm.PersistSlotsAfterEdit();

        ScanStatusText.Text = duplicateOf.Length > 0
            ? $"{slot.Slot} ← {barcode}（与 {duplicateOf} 重复，已允许）"
            : $"{slot.Slot} ← {barcode}";
        ScanStatusText.Foreground = duplicateOf.Length > 0 ? StatusWarnBrush : StatusOkBrush;

        _scanSlotIndex++;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            PushSlotsToSheet();
            UpdateScanStatusLabels();
        });

        BarcodeInput.Clear();
        BarcodeInput.Focus();
    }
}
