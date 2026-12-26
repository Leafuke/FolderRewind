using FolderRewind.Services;
using System;
using System.Text.Json.Serialization;

namespace FolderRewind.Models
{
    /// <summary>
    /// Schedule entry: supports Month/Day/Hour/Minute granularity.
    /// MonthSelection: 0 = every month (wildcard), 1-12 = specific month.
    /// DaySelection:   0 = every day (wildcard), 1-31 = specific day.
    /// A month-end rule is persisted as February 31 plus MonthEndMonthSelection.
    /// Both indices survive a legacy dropdown round-trip, but the legacy scheduler never matches the pair.
    /// </summary>
    public class ScheduleEntry : ObservableObject
    {
        private int _monthSelection;
        private int _daySelection;
        private int? _monthEndMonthSelection;
        private int _hour = 8;
        private int _minute;
        private DateTime _lastTriggeredUtc = DateTime.MinValue;

        public int MonthSelection { get => _monthSelection; set { if (SetProperty(ref _monthSelection, value)) NotifyDate(); } }
        public int DaySelection { get => _daySelection; set { if (SetProperty(ref _daySelection, value)) NotifyDate(); } }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MonthEndMonthSelection
        {
            get => _monthEndMonthSelection;
            set { if (SetProperty(ref _monthEndMonthSelection, value)) NotifyDate(); }
        }

        [JsonIgnore]
        public bool LastDayOfMonth => MonthSelection == 2 && DaySelection == 31 && MonthEndMonthSelection is >= 0 and <= 12;

        // WinUI may briefly clear selection while loading either dropdown.
        [JsonIgnore]
        public int MonthOptionIndex
        {
            get => LastDayOfMonth ? MonthEndMonthSelection.GetValueOrDefault() : MonthSelection;
            set
            {
                if (value is < 0 or > 12 || value == MonthOptionIndex) return;
                if (LastDayOfMonth) MonthEndMonthSelection = value;
                else { MonthEndMonthSelection = null; MonthSelection = value; }
            }
        }

        [JsonIgnore]
        public int DayOptionIndex
        {
            get => LastDayOfMonth ? 32 : DaySelection is >= 0 and <= 31 ? DaySelection : -1;
            set
            {
                if (value is < 0 or > 32 || value == DayOptionIndex) return;
                // Publish the three fields together so two-way bindings cannot observe a partial date.
                var month = MonthOptionIndex;
                _monthEndMonthSelection = value == 32 ? month : null;
                _monthSelection = value == 32 ? 2 : month;
                _daySelection = value == 32 ? 31 : value;
                OnPropertyChanged(nameof(MonthEndMonthSelection));
                OnPropertyChanged(nameof(MonthSelection));
                OnPropertyChanged(nameof(DaySelection));
                NotifyDate();
            }
        }

        private void NotifyDate()
        {
            OnPropertyChanged(nameof(LastDayOfMonth));
            OnPropertyChanged(nameof(MonthOptionIndex));
            OnPropertyChanged(nameof(DayOptionIndex));
            OnPropertyChanged(nameof(IsMonthEnabled));
            OnPropertyChanged(nameof(NextRunDisplay));
        }

        [JsonIgnore]
        public bool IsMonthEnabled => DaySelection != 0;
        public int Hour { get => _hour; set { if (SetProperty(ref _hour, value)) OnPropertyChanged(nameof(NextRunDisplay)); } }
        public int Minute { get => _minute; set { if (SetProperty(ref _minute, value)) OnPropertyChanged(nameof(NextRunDisplay)); } }
        public DateTime LastTriggeredUtc { get => _lastTriggeredUtc; set => SetProperty(ref _lastTriggeredUtc, value); }

        [JsonIgnore]
        public string NextRunDisplay
        {
            get
            {
                var next = CalculateNextRun(DateTime.Now);
                return next.HasValue ? UserDisplayFormatter.ShortDateTime(next.Value) : I18n.GetString("Schedule_NoDate");
            }
        }

        internal AutomationScheduleCandidate ToCandidate()
            => new(MonthOptionIndex, DaySelection, Hour, Minute, LastTriggeredUtc) { IsMonthEnd = LastDayOfMonth };

        public DateTime? CalculateNextRun(DateTime now) => ToCandidate().CalculateNextRun(now);

        public bool ShouldTriggerNow(DateTime now) => ToCandidate().ShouldTriggerNow(now);
    }
}
