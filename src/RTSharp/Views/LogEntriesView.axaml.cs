using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using RTSharp.Models;
using RTSharp.ViewModels;
using RTSharp.Views.DataGridEx;
using Serilog.Events;
using System.Threading.Tasks;
using RTSharp.Shared.Abstractions.Client;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;

namespace RTSharp.Views;

public partial class LogEntriesView : VmUserControl<LogEntriesViewModel>
{
    public LogEntriesView()
    {
        InitializeComponent();

        // For Message col
        MainGrid.RowHeightEstimator = new LineCountRowHeightEstimator<LogEntry>(MainGrid, MainGrid.Columns[^1], x => x.Message);

        BindViewModelActions(vm => {
            vm!.ScrollToBottom = EvScrollToBottom;
            vm!.SetClipboardAsync = EvSetClipboard;
        }, vm => {
            vm!.ScrollToBottom = null;
            vm!.SetClipboardAsync = null;
        });
    }

    private readonly ISolidColorBrush DarkYellow = new SolidColorBrush(Color.FromUInt32(0xFF9B870C));

    private void EvLoadingRow(object sender, DataGridRowEventArgs e)
    {
        var dataObject = (LogEntry)e.Row.DataContext!;
        switch (dataObject.LogLevel) {
            case LogEventLevel.Verbose:
                e.Row.Background = Brushes.DarkGray;
                break;
            case LogEventLevel.Debug:
                e.Row.Background = Brushes.Gray;
                break;
            case LogEventLevel.Information:
                e.Row.ClearValue(DataGridRow.BackgroundProperty);
                break;
            case LogEventLevel.Warning:
                e.Row.Background = DarkYellow;
                break;
            case LogEventLevel.Error:
                e.Row.Background = Brushes.Red;
                break;
            case LogEventLevel.Fatal:
                e.Row.Background = Brushes.DarkRed;
                break;
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private void EvScrollToBottom()
    {
        if (!this.IsAttachedToVisualTree())
            return;

        if (!MainGrid.IsFocused && ViewModel!.LogEntries.Count > 2) {
            try {
                MainGrid.ScrollIntoView(ViewModel!.LogEntries[^2], null);
            }
            catch { }
        }
    }

    private void EvGotFocus(object sender, FocusChangedEventArgs e)
    {

    }

    private void EvLostFocus(object sender, FocusChangedEventArgs e)
    {

    }

    public async Task EvSetClipboard(string Input)
    {
        var clipboardObj = App.MainWindow.Clipboard;
        if (clipboardObj != null)
            await clipboardObj.SetTextAsync(Input);
    }
}
