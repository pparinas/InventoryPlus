using InventoryPlus.Models;
using Microsoft.JSInterop;
using Supabase;

namespace InventoryPlus.Services
{
    /// <summary>Employees, the full/half-day work calendar, and paying salaries into OPEX.</summary>
    public class StaffService
    {
        private readonly Client _supabase;
        private readonly InventoryService _inventory;
        private Guid _owner;

        public StaffService(Client supabase, InventoryService inventory)
        {
            _supabase = supabase;
            _inventory = inventory;
        }

        public List<Employee> Employees { get; private set; } = new();
        public List<WorkDay> WorkDays { get; private set; } = new();
        /// <summary>Set when the tables can't be read, usually because the staff database update hasn't been run.</summary>
        public string? LoadError { get; private set; }
        public event Action? OnStateChanged;
        private void Changed() => OnStateChanged?.Invoke();

        public async Task LoadAsync(string userId)
        {
            if (!Guid.TryParse(userId, out _owner)) return;
            try
            {
                var employees = _supabase.From<Employee>().Where(e => e.OwnerGuid == _owner).Get();
                var days = _supabase.From<WorkDay>().Where(d => d.OwnerGuid == _owner).Get();
                await Task.WhenAll(employees, days);
                Employees = employees.Result.Models.Where(e => !e.IsArchived).OrderBy(e => e.Name).ToList();
                WorkDays = days.Result.Models;
                LoadError = null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"StaffService.LoadAsync error: {ex.Message}");
                LoadError = ex.Message;
            }
            Changed();
        }

        // ── Employees ──────────────────────────────────────────────────────────

        public async Task SaveEmployeeAsync(Employee e)
        {
            e.OwnerGuid = _owner;
            e.Name = e.Name.Trim();
            e.DailyRate = Math.Round(e.DailyRate, 2);
            await _supabase.From<Employee>().Upsert(e);
            if (!Employees.Contains(e)) Employees.Add(e);
            Employees = Employees.OrderBy(x => x.Name).ToList();
            Changed();
        }

        /// <summary>Hides the employee; their worked days and payments stay on record.</summary>
        public async Task RemoveEmployeeAsync(Employee e)
        {
            e.IsArchived = true;
            await _supabase.From<Employee>().Upsert(e);
            Employees.Remove(e);
            Changed();
        }

        // ── Work days ──────────────────────────────────────────────────────────

        public WorkDay? DayFor(Guid employeeId, DateTime date) =>
            WorkDays.FirstOrDefault(d => d.EmployeeId == employeeId && d.Day.StartsWith(WorkDay.DayKey(date)));

        /// <summary>Marks a day as "full", "half", or clears it (null). Paid days can't be changed.</summary>
        public async Task SetDayAsync(Employee e, DateTime date, string? kind)
        {
            var existing = DayFor(e.Guid, date);
            if (existing?.IsPaid == true) throw new InvalidOperationException("This day is already paid, so it can't be changed.");

            if (kind == null)
            {
                if (existing == null) return;
                await _supabase.From<WorkDay>().Delete(existing);
                WorkDays.Remove(existing);
            }
            else
            {
                var day = existing ?? new WorkDay
                {
                    OwnerGuid = _owner, EmployeeId = e.Guid, Day = WorkDay.DayKey(date)
                };
                // A new mark uses today's rate; changing full↔half keeps the rate it was marked with.
                if (existing == null) day.Rate = e.DailyRate;
                day.Kind = kind;
                day.Amount = WorkDay.AmountFor(kind, day.Rate);
                await _supabase.From<WorkDay>().Upsert(day);
                if (existing == null) WorkDays.Add(day);
            }
            Changed();
        }

        // ── Pay ────────────────────────────────────────────────────────────────

        public IEnumerable<WorkDay> UnpaidDays(Guid employeeId, DateTime through) =>
            WorkDays.Where(d => d.EmployeeId == employeeId && !d.IsPaid && d.Date <= through.Date).OrderBy(d => d.Day);

        /// <summary>
        /// Pays every unpaid day up to <paramref name="through"/>: the days are marked paid and one
        /// Salaries expense is added to OPEX, in a single database step. Returns the amount paid.
        /// </summary>
        public async Task<double> PayAsync(Employee e, DateTime through, IJSRuntime js)
        {
            var days = UnpaidDays(e.Guid, through).ToList();
            if (days.Count == 0) return 0;

            var opexId = Guid.NewGuid();
            var name = days[0].Day == days[^1].Day
                ? $"Salary – {e.Name} ({days[0].Date:MMM d})"
                : $"Salary – {e.Name} ({days[0].Date:MMM d} – {days[^1].Date:MMM d})";

            var res = await _supabase.Rpc("pay_employee", new Dictionary<string, object>
            {
                ["p_employee_id"] = e.Guid.ToString(),
                ["p_through"] = WorkDay.DayKey(through),
                ["p_opex_guid"] = opexId.ToString(),
                ["p_name"] = name
            });
            var paid = double.TryParse(res?.Content?.Trim('"'), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : days.Sum(d => d.Amount);
            if (paid <= 0) return 0;

            // Mirror what the database did, so OPEX and Reports update without a reload
            foreach (var d in days) d.PaidOpexId = opexId;
            _inventory.OpexItems.Insert(0, new Opex
            {
                Guid = opexId, OwnerGuid = _owner, Name = name, Category = "Salaries",
                Amount = paid, Date = DateTime.Now, Note = "Paid from the Staff page"
            });
            await _inventory.SaveCacheAsync(js);
            _inventory.NotifyStateChanged();
            Changed();
            return paid;
        }
    }
}
