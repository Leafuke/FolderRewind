using FolderRewind.Services;
using System;
using System.Text.Json.Serialization;

namespace FolderRewind.Models
{
    /// <summary>
    /// Schedule entry: supports Month/Day/Hour/Minute granularity.
    /// MonthSelection: 0 = every month (wildcard), 1-12 = specific month.
    /// DaySelection:   0 = every day (wildcard), 1-31 = specific day.
    /// When DaySelection=0, MonthSelection is ignored (runs daily).
    /// </summary>
    public class ScheduleEntry : ObservableObject
    {
        private int _monthSelection = 0;
        private int _daySelection = 0;
        private int _hour = 8;
        private int _minute = 0;
        private DateTime _lastTriggeredUtc = DateTime.MinValue;

        public int MonthSelection { get => _monthSelection; set { if (SetProperty(ref _monthSelection, value)) OnPropertyChanged(nameof(NextRunDisplay)); } }
        public int DaySelection { get => _daySelection; set { if (SetProperty(ref _daySelection, value)) { OnPropertyChanged(nameof(NextRunDisplay)); OnPropertyChanged(nameof(IsMonthEnabled)); } } }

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
                return next.HasValue ? UserDisplayFormatter.ShortDateTime(next.Value) : "-";
            }
        }

        internal AutomationScheduleCandidate ToCandidate()
            => new(MonthSelection, DaySelection, Hour, Minute, LastTriggeredUtc);

        public DateTime? CalculateNextRun(DateTime now) => ToCandidate().CalculateNextRun(now);

        public bool ShouldTriggerNow(DateTime now) => ToCandidate().ShouldTriggerNow(now);
    }
}
