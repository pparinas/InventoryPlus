using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using InventoryPlus.Models;
using InventoryPlus.Services;

namespace InventoryPlus.Pages
{
    [Authorize]
    public partial class Staff : ComponentBase, IDisposable
    {
        [Inject] public StaffService StaffSvc { get; set; } = default!;
        [Inject] public SettingsService AppSettings { get; set; } = default!;
        [Inject] public ToastService Toast { get; set; } = default!;
        [Inject] public Microsoft.JSInterop.IJSRuntime JS { get; set; } = default!;


        protected DateTime month = new(DateTime.Today.Year, DateTime.Today.Month, 1);
        protected DateTime? openDay;
        protected Employee? payEmployee;
        protected bool showEmployees, busy;

        protected class EmployeeRow
        {
            public Employee? Original;
            public string Name = "";
            public double? Rate;
        }
        protected List<EmployeeRow> editing = new();

        private static readonly string[] Palette = { "#6366f1", "#10b981", "#f59e0b", "#ef4444", "#06b6d4", "#a855f7", "#ec4899", "#84cc16" };

        /// <summary>Stable color per employee, so adding someone doesn't recolor everyone else.</summary>
        protected static string ColorOf(Employee e) => Palette[(int)((uint)e.Guid.GetHashCode() % Palette.Length)];

        protected override void OnInitialized() => StaffSvc.OnStateChanged += Refresh;
        private void Refresh() => InvokeAsync(StateHasChanged);
        public void Dispose() => StaffSvc.OnStateChanged -= Refresh;

        protected IEnumerable<WorkDay> MonthDays(Employee e) =>
            StaffSvc.WorkDays.Where(d => d.EmployeeId == e.Guid && d.Date.Year == month.Year && d.Date.Month == month.Month);

        protected async Task SetDay(Employee e, DateTime day, string? kind)
        {
            busy = true;
            try { await StaffSvc.SetDayAsync(e, day, kind); }
            catch (Exception ex) { Toast.Show(ex.Message, "error"); }
            finally { busy = false; }
        }

        protected async Task ConfirmPay()
        {
            if (payEmployee is not Employee e) return;
            busy = true;
            try
            {
                var paid = await StaffSvc.PayAsync(e, DateTime.Today, JS);
                Toast.Show(paid > 0 ? $"Paid {e.Name} ₱{AppSettings.FormatPrice(paid)}. Added to OPEX as Salaries." : "Nothing to pay.", paid > 0 ? "success" : "info");
                payEmployee = null;
            }
            catch (Exception ex) { Toast.Show($"Payment failed: {ex.Message}", "error"); }
            finally { busy = false; }
        }

        protected void OpenEmployees()
        {
            editing = StaffSvc.Employees.Select(e => new EmployeeRow { Original = e, Name = e.Name, Rate = e.DailyRate }).ToList();
            if (editing.Count == 0) editing.Add(new EmployeeRow());
            showEmployees = true;
        }

        protected async Task SaveEmployee(EmployeeRow row)
        {
            if (string.IsNullOrWhiteSpace(row.Name)) { Toast.Show("Enter a name.", "error"); return; }
            if (row.Rate is not > 0) { Toast.Show("Enter the pay for a full day.", "error"); return; }
            busy = true;
            try
            {
                var e = row.Original ?? new Employee();
                e.Name = row.Name;
                e.DailyRate = row.Rate!.Value;
                await StaffSvc.SaveEmployeeAsync(e);
                row.Original = e;
                Toast.Show($"{e.Name} saved.", "success");
            }
            catch (Exception ex) { Toast.Show($"Couldn't save: {ex.Message}", "error"); }
            finally { busy = false; }
        }

        protected async Task RemoveEmployee(EmployeeRow row)
        {
            if (row.Original is not Employee e) return;
            if (StaffSvc.UnpaidDays(e.Guid, DateTime.MaxValue).Any())
            {
                Toast.Show($"{e.Name} still has unpaid days. Pay them first.", "error");
                return;
            }
            busy = true;
            try
            {
                await StaffSvc.RemoveEmployeeAsync(e);
                editing.Remove(row);
                Toast.Show($"{e.Name} removed. Their past days stay on record.", "info");
            }
            catch (Exception ex) { Toast.Show($"Couldn't remove: {ex.Message}", "error"); }
            finally { busy = false; }
        }
    }
}
