using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace M30TestApp.Wpf.Views;

/// <summary>
/// 批量录入规则行：起始号 + 结束号 + 数值 + 附加。
/// 一行 = 一个区间，区间内所有点共用同一组配置：
///   起始号 1、结束号 3、温度 25 → T1/T2/T3 都是 25℃；
///   起始号 4、结束号 7、温度 85 → T4/T5/T6/T7 都是 85℃。
/// 结束号留空表示单个点。
/// </summary>
public sealed class PointBatchRuleInput : INotifyPropertyChanged
{
    private string _start = "";
    private string _end = "";
    private string _value = "";
    private string _extra = "";

    public PointBatchRuleInput()
    {
    }

    public PointBatchRuleInput(string start, string end, string value, string extra, string prefix = "")
    {
        _start = start;
        _end = end;
        _value = value;
        _extra = extra;
        _prefix = prefix;
    }

    private string _prefix = "";
    /// <summary>点位前缀（温度 T / 压力 P），用于行尾「T1-T3 共 3 个点」汇总。</summary>
    public string Prefix
    {
        get => _prefix;
        set
        {
            if (_prefix == value) return;
            _prefix = value;
            OnPropertyChanged(nameof(Summary));
        }
    }

    /// <summary>行尾汇总：如「T1-T3 共 3 个点」；起始/结束号不合法时提示格式错误。</summary>
    public string Summary
    {
        get
        {
            var s = Start.Trim();
            if (s.Length == 0) return "";
            if (string.IsNullOrWhiteSpace(Value) && string.IsNullOrWhiteSpace(Extra))
                return "未填数值";
            if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) || start <= 0)
                return "格式错误";
            var end = start;
            var e = End.Trim();
            if (e.Length > 0 &&
                (!int.TryParse(e, NumberStyles.Integer, CultureInfo.InvariantCulture, out end) || end <= 0 || end < start))
                return "格式错误";
            var count = end - start + 1;
            var p = Prefix ?? "";
            return start == end
                ? $"{p}{start} 共 {count} 个点"
                : $"{p}{start}-{p}{end} 共 {count} 个点";
        }
    }

    public string Start
    {
        get => _start;
        set
        {
            if (_start == value) return;
            _start = value;
            OnPropertyChanged(nameof(Start));
            OnPropertyChanged(nameof(Summary));
        }
    }

    public string End
    {
        get => _end;
        set
        {
            if (_end == value) return;
            _end = value;
            OnPropertyChanged(nameof(End));
            OnPropertyChanged(nameof(Summary));
        }
    }

    public string Value
    {
        get => _value;
        set
        {
            if (_value == value) return;
            _value = value;
            OnPropertyChanged(nameof(Value));
        }
    }

    public string Extra
    {
        get => _extra;
        set
        {
            if (_extra == value) return;
            _extra = value;
            OnPropertyChanged(nameof(Extra));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal bool IsBlank =>
        string.IsNullOrWhiteSpace(Start) &&
        string.IsNullOrWhiteSpace(End) &&
        string.IsNullOrWhiteSpace(Value) &&
        string.IsNullOrWhiteSpace(Extra);

    /// <summary>是否填了实际配置（数值或附加）；只有起始号/结束号但没填数值的行视为未完成，忽略。</summary>
    internal bool HasConfig =>
        !string.IsNullOrWhiteSpace(Value) || !string.IsNullOrWhiteSpace(Extra);

    internal PointBatchRuleInput Clone() => new(Start.Trim(), End.Trim(), Value.Trim(), Extra.Trim(), Prefix);

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public partial class PointBatchEditorWindow : Window, INotifyPropertyChanged
{
    private string _totalCountText = "总点数：0 个";
    private readonly string _prefix;
    private bool _syncingStarts;

    public PointBatchEditorWindow(
        string title,
        string valueHeader,
        string extraHeader,
        string hint,
        IEnumerable<PointBatchRuleInput> rows,
        string prefix = "")
    {
        InitializeComponent();
        Title = title;
        ValueColumn.Header = valueHeader;
        ExtraColumn.Header = extraHeader;
        HintTextBlock.Text = hint;
        _prefix = prefix ?? "";

        foreach (var row in rows)
        {
            var copy = row.Clone();
            copy.Prefix = _prefix;
            Rules.Add(copy);
        }
        if (Rules.Count == 0)
            Rules.Add(new PointBatchRuleInput { Start = "1", Prefix = _prefix });

        Rules.CollectionChanged += Rules_CollectionChanged;
        foreach (var row in Rules)
            row.PropertyChanged += Row_PropertyChanged;
        DataContext = this;
        RecalculateCounts();
    }

    public ObservableCollection<PointBatchRuleInput> Rules { get; } = new();

    public IReadOnlyList<PointBatchRuleInput> ResultRules { get; private set; } =
        Array.Empty<PointBatchRuleInput>();

    public string TotalCountText
    {
        get => _totalCountText;
        private set
        {
            if (_totalCountText == value) return;
            _totalCountText = value;
            OnPropertyChanged(nameof(TotalCountText));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Rules_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (PointBatchRuleInput row in e.OldItems)
                row.PropertyChanged -= Row_PropertyChanged;

        if (e.NewItems is not null)
            foreach (PointBatchRuleInput row in e.NewItems)
                row.PropertyChanged += Row_PropertyChanged;

        RecalculateCounts();
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        RecalculateCounts();
        if (_syncingStarts) return;
        if (e.PropertyName is not (nameof(PointBatchRuleInput.Start) or nameof(PointBatchRuleInput.End))) return;
        if (sender is PointBatchRuleInput row)
            SyncFollowingStarts(row);
    }

    /// <summary>
    /// 上一行起始号/结束号变化后，自动把下一行起始号改成「上一行结束号 + 1」，
    /// 并继续往后顺延，避免区间重叠/重复录入。
    /// </summary>
    private void SyncFollowingStarts(PointBatchRuleInput changed)
    {
        var index = Rules.IndexOf(changed);
        if (index < 0 || index >= Rules.Count - 1) return;

        _syncingStarts = true;
        try
        {
            for (var i = index; i < Rules.Count - 1; i++)
            {
                var current = Rules[i];
                var next = Rules[i + 1];
                if (next.IsBlank) break;
                if (!TryEffectiveEnd(current, out var end)) break;

                var nextStart = end + 1;
                var text = nextStart.ToString(CultureInfo.InvariantCulture);
                if (next.Start != text) next.Start = text;

                // 下一行原来的结束号如果被顺延后的起始号顶掉，至少收敛成单点，避免结束号 < 起始号
                if (int.TryParse(next.End.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var nextEnd)
                    && nextEnd < nextStart)
                    next.End = text;
            }
        }
        finally
        {
            _syncingStarts = false;
        }
        RecalculateCounts();
    }

    private static bool TryEffectiveEnd(PointBatchRuleInput row, out int end)
    {
        end = 0;
        if (!int.TryParse(row.Start.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)
            || start <= 0)
            return false;

        end = start;
        if (string.IsNullOrWhiteSpace(row.End)) return true;
        if (!int.TryParse(row.End.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out end)
            || end <= 0 || end < start)
            return false;
        return true;
    }

    private void RecalculateCounts()
    {
        var total = 0;
        var hasError = false;
        foreach (var row in Rules.Where(r => !r.IsBlank && r.HasConfig))
        {
            if (TryRowCount(row, out var count))
                total += count;
            else
                hasError = true;
        }

        TotalCountText = hasError
            ? $"总点数：{total.ToString(CultureInfo.InvariantCulture)} 个（有起始号/结束号错误）"
            : $"总点数：{total.ToString(CultureInfo.InvariantCulture)} 个";
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        RuleGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        RuleGrid.CommitEdit(DataGridEditingUnit.Row, true);

        // 只有起止号、没填数值的行（例如新增后未填完）忽略，不拦着保存
        var activeRows = Rules.Where(r => !r.IsBlank && r.HasConfig).ToList();
        if (activeRows.Count == 0)
        {
            ResultRules = Array.Empty<PointBatchRuleInput>();
            DialogResult = true;
            return;
        }

        var badRow = activeRows.FirstOrDefault(r => !TryRowCount(r, out _));
        if (badRow is not null)
        {
            AppDialog.Show(
                $"起始号 / 结束号格式不正确：起始号 {badRow.Start}，结束号 {badRow.End}\n\n" +
                "起始号、结束号都必须是大于 0 的整数，且结束号不能小于起始号（结束号可留空表示单个点）。",
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ResultRules = activeRows.Select(r => r.Clone()).ToList();
        DialogResult = true;
    }

    private static bool TryRowCount(PointBatchRuleInput row, out int count)
    {
        count = 0;
        if (!int.TryParse(row.Start.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)
            || start <= 0)
            return false;

        var end = start;
        if (!string.IsNullOrWhiteSpace(row.End))
        {
            if (!int.TryParse(row.End.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out end)
                || end <= 0 || end < start)
                return false;
        }

        count = end - start + 1;
        return true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void AddRow_Click(object sender, RoutedEventArgs e)
    {
        // 温度点/压力点编号一定连续：新行的起始号默认接上一行末尾 +1
        var next = NextStartNumber();
        var row = new PointBatchRuleInput
        {
            Start = next.ToString(CultureInfo.InvariantCulture),
            Prefix = _prefix,
        };
        Rules.Add(row);
        RuleGrid.ScrollIntoView(row);
        ClearStatusText.Text = $"已新增一行，起始号默认 {next}";
    }

    /// <summary>下一行默认起始号 = 当前所有行里最大的结束号（或起始号）+ 1。</summary>
    private int NextStartNumber()
    {
        var max = 0;
        foreach (var row in Rules.Where(r => !r.IsBlank))
        {
            if (int.TryParse(row.Start.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start)
                && start > max)
                max = start;
            if (int.TryParse(row.End.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var end)
                && end > max)
                max = end;
        }
        return max + 1;
    }

    /// <summary>一键清空全部规则行（保留一行空白供继续录入）。</summary>
    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        Rules.Clear();
        Rules.Add(new PointBatchRuleInput { Start = "1", Prefix = _prefix });
        ClearStatusText.Text = "已清空，可以重新录入";
    }

    private void DeleteRuleRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PointBatchRuleInput row })
            Rules.Remove(row);
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
