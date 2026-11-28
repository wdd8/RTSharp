using Avalonia.Media;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using DynamicData;

using RTSharp.Plugin;

using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Drawing;
using LiveChartsCore.Kernel.Sketches;
using LiveChartsCore.Measure;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Painting;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

using RTSharp.Core;
using RTSharp.Core.TorrentPolling;
using RTSharp.Shared.Abstractions.Client;

using SkiaSharp;

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.InteropServices;

namespace RTSharp.ViewModels
{
    public class DataProvidersViewModel : ObservableViewModel
    {
        private bool SpeedChartEnabled;

        public ObservableCollection<DataProviderItemViewModel> Items { get; } = new();

        public DataProvidersViewModel()
        {
            using (var scope = Core.ServiceProvider.CreateScope()) {
                var lookMonitor = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<Config.Models.Look>>();
                SpeedChartEnabled = lookMonitor.CurrentValue.DataProviders.SpeedChartEnabled;
                AddDisposable(lookMonitor.OnChange(look => Dispatcher.UIThread.Post(() => {
                    SpeedChartEnabled = look.DataProviders.SpeedChartEnabled;
                    foreach (var item in Items)
                        item.SpeedChartEnabled = SpeedChartEnabled;
                }))!);
            }

            AddDisposable(Plugins.DataProviders
                .Connect()
                .AutoRefreshOnObservable(x => x.State)
                .ObserveOn(AvaloniaSynchronizationContext.Current!)
                .Subscribe((Action<IChangeSet<RTSharpDataProvider>>)(x => {
                    // Data providers listed before this subscribes arrive as one range
                    foreach (var change in x.Flatten()) {
                        var item = Items.FirstOrDefault(i => i.DataProvider.InstanceId == change.Current.InstanceId);
                        if (item == default) {
                            if (change.Reason != ListChangeReason.Remove)
                                AddItem(change.Current);
                        } else {
                            if (change.Reason == ListChangeReason.Remove) {
                                Items.Remove(item);
                                item.Dispose();
                                continue;
                            }

                            var wasInactive = item.DataProvider.State == Shared.Abstractions.DataProviderState.INACTIVE;
                            item.DataProvider.State = change.Current.State.Value;

                            if (wasInactive && item.DataProvider.State != Shared.Abstractions.DataProviderState.INACTIVE)
                                item.BreakSpeedChartLine();

                            if (item.DataProvider.State != Shared.Abstractions.DataProviderState.INACTIVE)
                                item.DataProvider.Latency = Shared.Utils.Converters.ToAgoString(change.Current.AttachedDaemonService.Latency.Value);
                            else
                                item.DataProvider.Latency = "?";
                        }
                    }
                })));

            TorrentPolling.Torrents.Changed += TorrentPolling_TorrentBatchChange;
            AddDisposable(Disposable.Create(() => TorrentPolling.Torrents.Changed -= TorrentPolling_TorrentBatchChange));
            AddDisposable(Disposable.Create(() => {
                foreach (var item in Items)
                    item.Dispose();
            }));

            void showPendingChanges(object? sender, EventArgs e)
            {
                if (!Items.Any(i => i.DataProvider.State != Shared.Abstractions.DataProviderState.INACTIVE))
                    return;

                var now = DateTime.Now;
                foreach (var item in Items)
                    item.ShowPendingChanges(now);
            }

            var displayTimer = ((AppViewModel)Avalonia.Application.Current!.DataContext!).DisplayTimer;
            displayTimer.Tick += showPendingChanges;
            AddDisposable(Disposable.Create(() => displayTimer.Tick -= showPendingChanges));
        }

        private DataProviderItemViewModel AddItem(RTSharpDataProvider DataProvider)
        {
            var model = new Models.DataProvider {
                DisplayName = DataProvider.Config.Plugin.Name,
                InstanceId = DataProvider.InstanceId,
                State = DataProvider.State.Value,
                Latency = Shared.Utils.Converters.ToAgoString(DataProvider.AttachedDaemonService.Latency.Value),
                TotalDLSpeed = 0,
                TotalUPSpeed = 0,
                ActiveTorrentCount = 0
            };

            var item = new DataProviderItemViewModel(model, DataProvider, SpeedChartEnabled);

            var index = 0;
            while (index < Items.Count && StringComparer.CurrentCultureIgnoreCase.Compare(Items[index].DataProvider.DisplayName, model.DisplayName) <= 0)
                index++;
            Items.Insert(index, item);

            return item;
        }

        private void TorrentPolling_TorrentBatchChange(object? sender, TorrentStoreChangeSet e)
        {
            var vm = Items.FirstOrDefault(x => x.DataProvider.InstanceId == e.DataProvider.Host.InstanceId);

            /*
             * Torrents and the list of data providers reach the UI thread separately, so a data provider's first torrents can
             * come before it's listed here.
             */
            if (vm == null) {
                if (!Plugins.DataProviders.Items.Contains(e.DataProvider))
                    return;
                vm = AddItem(e.DataProvider);
            }

            vm.ApplyTorrentsChanges(e);
        }
    }

    public partial class DataProviderItemViewModel : ObservableViewModel
    {
        private enum SPEED_CHART_MODE
        {
            DOWNLOAD,
            UPLOAD
        }

        private static readonly TimeSpan SPEED_CHART_WINDOW = TimeSpan.FromMinutes(2);

        private readonly record struct TorrentStats(ulong DLSpeed, ulong UPSpeed, bool Active);
        private readonly Dictionary<Models.Torrent, TorrentStats> PreviousTorrentStats = new(ReferenceEqualityComparer.Instance);

        private ulong DLSpeed;
        private ulong UPSpeed;
        private uint ActiveTorrentCount;

        private readonly List<(DateTime When, ulong DLSpeed, ulong UPSpeed)> PendingSpeedChartSamples = new();

        private SPEED_CHART_MODE? CurrentSpeedChartMode;
        private bool SpeedChartWasIdle = true;

        private readonly Axis SpeedChartXAxis;

        private readonly Axis SpeedChartYAxis;

        private double SpeedChartYAxisTopValue = 1;

        public Models.DataProvider DataProvider { get; }

        public RTSharpDataProvider DpInstance { get; }

        public IBrush PluginColor { get; }

        public bool CanShowLogs => DpInstance.Instance.Capabilities.GetLogs;

        [RelayCommand]
        private void ShowLogs()
        {
            var view = new Views.DataProviderLogsView {
                DataContext = new DataProviderLogsViewModel(DpInstance)
            };
            Views.Util.DockUtils.SpawnToolWindow(view);
        }

        public ObservableCollection<DateTimePoint> DLSpeedChartValues { get; } = new();

        public ObservableCollection<DateTimePoint> UPSpeedChartValues { get; } = new();

        public ISeries[] SpeedChartSeries { get; }

        public ICartesianAxis[] SpeedChartXAxes { get; }

        public ICartesianAxis[] SpeedChartYAxes { get; }

        [ObservableProperty]
        public partial bool SpeedChartEnabled { get; set; }

        partial void OnSpeedChartEnabledChanged(bool value)
        {
            if (value)
                return;

            PendingSpeedChartSamples.Clear();
            DLSpeedChartValues.Clear();
            UPSpeedChartValues.Clear();
            CurrentSpeedChartMode = null;
            SpeedChartWasIdle = true;
            UpdateYAxisScale();
        }

        [ObservableProperty]
        public partial string SpeedChartTopLabel { get; set; } = String.Empty;

        [ObservableProperty]
        public partial bool SpeedChartTopLabelVisible { get; set; }

        public DataProviderItemViewModel(Models.DataProvider Dp, RTSharpDataProvider DpInstance, bool SpeedChartEnabled)
        {
            DataProvider = Dp;
            this.DpInstance = DpInstance;
            this.SpeedChartEnabled = SpeedChartEnabled;
            PluginColor = new SolidColorBrush(Color.Parse(DpInstance.Config.Plugin.Color ?? "#000000"));

            var dlSpeedPaint = new SolidColorPaint(SKColor.Parse("#D64040")) {
                StrokeThickness = 2
            };
            var dlSpeedFill = new SolidColorPaint(SKColor.Parse("#D64040"));

            var upSpeedPaint = new SolidColorPaint(SKColor.Parse("#40D640")) {
                StrokeThickness = 2
            };
            var upSpeedFill = new SolidColorPaint(SKColor.Parse("#40D640"));

            SpeedChartSeries = [
                new LineSeries<DateTimePoint> {
                    Name = "DL",
                    Values = DLSpeedChartValues,
                    Fill = dlSpeedFill,
                    Stroke = dlSpeedPaint,
                    GeometrySize = 0,
                    LineSmoothness = 1,
                    AnimationsSpeed = TimeSpan.Zero,
                    EasingFunction = null,
                    DataPadding = new LvcPoint(0, 0)
                },
                new LineSeries<DateTimePoint> {
                    Name = "UP",
                    Values = UPSpeedChartValues,
                    Fill = upSpeedFill,
                    Stroke = upSpeedPaint,
                    GeometrySize = 0,
                    LineSmoothness = 1,
                    AnimationsSpeed = TimeSpan.Zero,
                    EasingFunction = null,
                    DataPadding = new LvcPoint(0, 0)
                }
            ];

            var now = DateTime.Now;

            SpeedChartXAxis = new Axis {
                IsVisible = false,
                UnitWidth = TimeSpan.FromSeconds(1).Ticks,
                MinLimit = (now - SPEED_CHART_WINDOW).Ticks,
                MaxLimit = now.Ticks,
                CustomSeparators = [],
                ShowSeparatorLines = false,
                Padding = new Padding(0)
            };

            SpeedChartXAxes = [SpeedChartXAxis];

            SpeedChartYAxis = new Axis {
                IsVisible = false,
                Position = AxisPosition.End,
                MinLimit = 0,
                MaxLimit = SpeedChartYAxisTopValue,
                MinStep = SpeedChartYAxisTopValue,
                ForceStepToMin = true,
                ShowSeparatorLines = false,
                CustomSeparators = [],
                Padding = new Padding(0)
            };

            SpeedChartYAxes = [SpeedChartYAxis];
        }

        public void ApplyTorrentsChanges(TorrentStoreChangeSet e)
        {
            foreach (var t in e.Removed) {
                if (PreviousTorrentStats.Remove(t, out var prev)) {
                    DLSpeed -= prev.DLSpeed;
                    UPSpeed -= prev.UPSpeed;
                    if (prev.Active)
                        ActiveTorrentCount--;
                }
            }

            foreach (var torrent in e.Added)
                ApplyTorrentChanges(torrent);

            foreach (var torrent in e.Refreshed)
                ApplyTorrentChanges(torrent);

#if DEBUG
            VerifyAgainstSnapshot();
#endif

            if (SpeedChartEnabled) {
                PendingSpeedChartSamples.Add((DateTime.Now, DLSpeed, UPSpeed));
            }
        }

        public void ShowPendingChanges(DateTime When)
        {
            DataProvider.TotalDLSpeed = DLSpeed;
            DataProvider.TotalUPSpeed = UPSpeed;
            DataProvider.ActiveTorrentCount = ActiveTorrentCount;

            if (DataProvider.State != Shared.Abstractions.DataProviderState.INACTIVE)
                DataProvider.Latency = Shared.Utils.Converters.ToAgoString(DpInstance.AttachedDaemonService.Latency.Value);

            if (SpeedChartEnabled) {
                AddPendingSpeedChartSamples();
                AdvanceXAxisWindow(When);
            }
        }

        private void AddPendingSpeedChartSamples()
        {
            foreach (var (when, dlSpeed, upSpeed) in PendingSpeedChartSamples)
                AddSpeedChartSample(when, dlSpeed, upSpeed);

            PendingSpeedChartSamples.Clear();
        }

#if DEBUG
        private void VerifyAgainstSnapshot()
        {
            var expectedDLSpeed = 0UL;
            var expectedUPSpeed = 0UL;
            var expectedActiveCount = 0U;

            foreach (var t in TorrentPolling.Torrents.GetSnapshot()) {
                if (t.DataOwner.Host.InstanceId != DataProvider.InstanceId)
                    continue;

                expectedDLSpeed += t.DLSpeed;
                expectedUPSpeed += t.UPSpeed;
                if (t.InternalState.HasFlag(Shared.Abstractions.TORRENT_STATE.ACTIVE))
                    expectedActiveCount++;
            }

            Debug.Assert(DLSpeed == expectedDLSpeed);
            Debug.Assert(UPSpeed == expectedUPSpeed);
            Debug.Assert(ActiveTorrentCount == expectedActiveCount);
        }
#endif

        private void ApplyTorrentChanges(Models.Torrent In)
        {
            var active = In.InternalState.HasFlag(Shared.Abstractions.TORRENT_STATE.ACTIVE);

            ref var prev = ref CollectionsMarshal.GetValueRefOrAddDefault(PreviousTorrentStats, In, out var exists);

            if (exists) {
                DLSpeed += In.DLSpeed - prev.DLSpeed;
                UPSpeed += In.UPSpeed - prev.UPSpeed;
                if (active && !prev.Active)
                    ActiveTorrentCount++;
                else if (!active && prev.Active)
                    ActiveTorrentCount--;
            } else {
                DLSpeed += In.DLSpeed;
                UPSpeed += In.UPSpeed;
                if (active)
                    ActiveTorrentCount++;
            }

            prev = new TorrentStats(In.DLSpeed, In.UPSpeed, active);
        }

        private void AddSpeedChartSample(DateTime When, ulong DLSpeed, ulong UPSpeed)
        {
            var isActive = DLSpeed > 0 || UPSpeed > 0;

            if (isActive && SpeedChartWasIdle) {
                var sampleBefore = When - TimeSpan.FromMilliseconds(1);

                DLSpeedChartValues.Add(new DateTimePoint(sampleBefore, 0));
                UPSpeedChartValues.Add(new DateTimePoint(sampleBefore, 0));
            }

            SpeedChartWasIdle = !isActive;

            SPEED_CHART_MODE chartMode = SPEED_CHART_MODE.UPLOAD;

            if (DLSpeed > UPSpeed) {
                chartMode = SPEED_CHART_MODE.DOWNLOAD;
            }

            if (UPSpeed >= DLSpeed) {
                chartMode = SPEED_CHART_MODE.UPLOAD;
            }

            var value = (double)(chartMode == SPEED_CHART_MODE.DOWNLOAD ? DLSpeed : UPSpeed);

            if (CurrentSpeedChartMode != null && CurrentSpeedChartMode != chartMode) {
                FillSwitchPoint(chartMode);
            }

            if (chartMode == SPEED_CHART_MODE.DOWNLOAD) {
                DLSpeedChartValues.Add(new DateTimePoint(When, value));
                UPSpeedChartValues.Add(new DateTimePoint(When, null));
            } else {
                DLSpeedChartValues.Add(new DateTimePoint(When, null));
                UPSpeedChartValues.Add(new DateTimePoint(When, value));
            }

            CurrentSpeedChartMode = chartMode;
            RemoveOldChartValues(When);
            UpdateYAxisScale();
        }

        public void BreakSpeedChartLine()
        {
            if (!SpeedChartEnabled)
                return;

            AddPendingSpeedChartSamples();
            if (DLSpeedChartValues.Count == 0)
                return;

            var now = DateTime.Now;
            DLSpeedChartValues.Add(new DateTimePoint(now, null));
            UPSpeedChartValues.Add(new DateTimePoint(now, null));

            CurrentSpeedChartMode = null;
            SpeedChartWasIdle = false;
        }

        private void FillSwitchPoint(SPEED_CHART_MODE Mode)
        {
            var lastIndex = DLSpeedChartValues.Count - 1;
            if (lastIndex < 0) {
                return;
            }

            if (Mode == SPEED_CHART_MODE.DOWNLOAD) {
                DLSpeedChartValues[lastIndex].Value = UPSpeedChartValues[lastIndex].Value;
            } else {
                UPSpeedChartValues[lastIndex].Value = DLSpeedChartValues[lastIndex].Value;
            }
        }

        public void AdvanceXAxisWindow(DateTime When)
        {
            SpeedChartXAxis.MaxLimit = When.Ticks;
            SpeedChartXAxis.MinLimit = (When - SPEED_CHART_WINDOW).Ticks;
            RemoveOldChartValues(When);
        }

        private void RemoveOldChartValues(DateTime When)
        {
            var cutoff = (When - SPEED_CHART_WINDOW).Ticks;

            while (DLSpeedChartValues.Count > 1 && DLSpeedChartValues[1].DateTime.Ticks < cutoff) {
                DLSpeedChartValues.RemoveAt(0);
                UPSpeedChartValues.RemoveAt(0);
            }
        }

        private void UpdateYAxisScale()
        {
            double maxValue = 0;
            foreach (var v in DLSpeedChartValues)
                if (v.Value > maxValue)
                    maxValue = v.Value.Value;
            foreach (var v in UPSpeedChartValues)
                if (v.Value > maxValue)
                    maxValue = v.Value.Value;

            SpeedChartYAxisTopValue = GetAxisCeiling(maxValue);
            SpeedChartYAxis.MaxLimit = SpeedChartYAxisTopValue;
            SpeedChartYAxis.MinStep = SpeedChartYAxisTopValue;
            SpeedChartTopLabelVisible = maxValue > 0;
            SpeedChartTopLabel = SpeedChartTopLabelVisible ? (Shared.Utils.Converters.GetSIDataSize((ulong)maxValue) + "/s") : String.Empty;
        }

        private static double GetAxisCeiling(double In)
        {
            if (In <= 0) {
                return 1;
            }

            var exp = Math.Floor(Math.Log10(In));
            var magnitude = Math.Pow(10, exp);
            var normalized = In / magnitude;

            var clamped = normalized switch {
                <= 1 => 1,
                <= 2 => 2,
                <= 5 => 5,
                _    => 10
            };

            return clamped * magnitude;
        }
    }
}
