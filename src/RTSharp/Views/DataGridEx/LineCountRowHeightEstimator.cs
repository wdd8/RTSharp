using System;
using System.Collections.Generic;

using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace RTSharp.Views.DataGridEx;

public sealed class LineCountRowHeightEstimator<T>(DataGrid Grid, DataGridColumn TextColumn, Func<T, string> GetText) : IDataGridRowHeightEstimator
{
    private IReadOnlyList<T> Source = [];

    private readonly List<long> RowLineCount = [];

    private double? MeasuredSingleLineHeight;

    private double SingleLineHeight => MeasuredSingleLineHeight ?? DefaultRowHeight;

    private double LineHeight;

    public double DefaultRowHeight { get; set; }

    public double RowHeightEstimate => RowLineCount.Count == 0 ? SingleLineHeight : OffsetTo(RowLineCount.Count) / RowLineCount.Count;

    public double RowDetailsHeightEstimate => 0;

    public double GetRowGroupHeaderHeightEstimate(int level) => DefaultRowHeight;

    public void RecordMeasuredHeight(int slot, double measuredHeight, bool hasDetails = false, double detailsHeight = 0)
    {
        if (slot < 0 || slot >= RowLineCount.Count || !(measuredHeight > 0) || LinesOf(slot) != 1)
            return;

        MeasuredSingleLineHeight = measuredHeight;
    }

    public void RecordRowGroupHeaderHeight(int slot, int level, double measuredHeight)
    {
    }

    public double GetEstimatedHeight(int slot, bool isRowGroupHeader = false, int rowGroupLevel = 0, bool hasDetails = false)
    {
        if (slot < 0 || slot >= RowLineCount.Count)
            return SingleLineHeight;

        return SingleLineHeight + (LinesOf(slot) - 1) * LineHeight;
    }

    public double CalculateTotalHeight(int totalSlotCount, int collapsedSlotCount, int[] rowGroupHeaderCounts, int detailsVisibleCount) =>
        OffsetTo(Math.Min(totalSlotCount, RowLineCount.Count));

    public int EstimateSlotAtOffset(double verticalOffset, int totalSlotCount)
    {
        var count = Math.Min(totalSlotCount, RowLineCount.Count);
        if (verticalOffset <= 0 || count <= 0)
            return 0;

        // First slot whose bottom edge lies below the offset
        int lo = 0, hi = count - 1;
        while (lo < hi) {
            var mid = lo + (hi - lo) / 2;
            if (OffsetTo(mid + 1) > verticalOffset)
                hi = mid;
            else
                lo = mid + 1;
        }

        return lo;
    }

    public double EstimateOffsetToSlot(int slot) => OffsetTo(Math.Clamp(slot, 0, RowLineCount.Count));

    public void UpdateFromDisplayedRows(int firstDisplayedSlot, int lastDisplayedSlot, double[] displayedHeights, double verticalOffset, double negVerticalOffset, int collapsedSlotCount, int detailsCount)
    {
        if (firstDisplayedSlot < 0 || firstDisplayedSlot >= RowLineCount.Count)
            return;

        if (TextColumn.GetCellContent(Source[firstDisplayedSlot]!) is not TextBlock text)
            return;

        if (FontManager.Current.TryGetGlyphTypeface(new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch), out var glyphTypeface))
            LineHeight = new TextMetrics(glyphTypeface, text.FontSize).LineHeight;
    }

    public void Reset()
    {
        MeasuredSingleLineHeight = null;
        LineHeight = 0;
    }

    public void OnDataSourceChanged(int newItemCount)
    {
        Source = Grid.ItemsSource as IReadOnlyList<T> ?? [];
        Reset();
        Recount(0, Source.Count);
    }

    public void OnItemsInserted(int startIndex, int count) => Recount(startIndex, RowLineCount.Count + count);

    public void OnItemsRemoved(int startIndex, int count) => Recount(startIndex, RowLineCount.Count - count);

    public void OnItemsMoved(int oldStartIndex, int newStartIndex, int count) => Recount(Math.Min(oldStartIndex, newStartIndex), RowLineCount.Count);

    public RowHeightEstimatorDiagnostics GetDiagnostics() => new() {
        AlgorithmName = "Line Count",
        CurrentRowHeightEstimate = RowHeightEstimate,
        TotalRowCount = RowLineCount.Count,
        EstimatedTotalHeight = OffsetTo(RowLineCount.Count),
        MinMeasuredHeight = SingleLineHeight,
        AverageMeasuredHeight = RowHeightEstimate,
        AdditionalInfo = $"LineHeight: {LineHeight}"
    };

    private long LinesBefore(int slot) => slot == 0 ? 0 : RowLineCount[slot - 1];

    private long LinesOf(int slot) => RowLineCount[slot] - LinesBefore(slot);

    // Height of rows 0..slot-1
    private double OffsetTo(int slot) => slot * SingleLineHeight + (LinesBefore(slot) - slot) * LineHeight;

    // Items already reflect the change being reported, so the line counts from index onwards are read again from them
    private void Recount(int index, int newCount)
    {
        RowLineCount.RemoveRange(index, RowLineCount.Count - index);

        var lines = LinesBefore(index);
        for (var x = index; x < newCount; x++) {
            lines += GetText(Source[x]).AsSpan().Count('\n') + 1;
            RowLineCount.Add(lines);
        }
    }
}
