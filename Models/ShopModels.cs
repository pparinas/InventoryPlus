using System;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace InventoryPlus.Models
{
    [Table("cashiers")]
    public class Cashier : BaseModel
    {
        [PrimaryKey("guid", true)] public Guid Guid { get; set; } = Guid.NewGuid();
        [Column("owner_guid")] public Guid OwnerGuid { get; set; }
        [Column("name")] public string Name { get; set; } = string.Empty;
        [Column("pin_hash")] public string PinHash { get; set; } = string.Empty;
        [Column("is_archived")] public bool IsArchived { get; set; }
    }

    [Table("register_shifts")]
    public class RegisterShift : BaseModel
    {
        [PrimaryKey("guid", true)] public Guid Guid { get; set; } = Guid.NewGuid();
        [Column("owner_guid")] public Guid OwnerGuid { get; set; }
        [Column("cashier_name")] public string CashierName { get; set; } = string.Empty;
        [Column("opened_at")] public DateTime OpenedAt { get; set; } = DateTime.Now;
        [Column("opening_cash")] public double OpeningCash { get; set; }
        [Column("closed_at")] public DateTime? ClosedAt { get; set; }
        [Column("expected_cash")] public double? ExpectedCash { get; set; }
        [Column("counted_cash")] public double? CountedCash { get; set; }
        [Column("note")] public string Note { get; set; } = string.Empty;
    }

    [Table("credit_payments")]
    public class CreditPayment : BaseModel
    {
        [PrimaryKey("guid", true)] public Guid Guid { get; set; } = Guid.NewGuid();
        [Column("owner_guid")] public Guid OwnerGuid { get; set; }
        [Column("customer_name")] public string CustomerName { get; set; } = string.Empty;
        [Column("amount")] public double Amount { get; set; }
        [Column("payment_method")] public string PaymentMethod { get; set; } = "Cash";
        [Column("cashier_name")] public string CashierName { get; set; } = string.Empty;
        [Column("note")] public string Note { get; set; } = string.Empty;
        [Column("date")] public DateTime Date { get; set; } = DateTime.Now;
    }

    [Table("employees")]
    public class Employee : BaseModel
    {
        [PrimaryKey("guid", true)] public Guid Guid { get; set; } = Guid.NewGuid();
        [Column("owner_guid")] public Guid OwnerGuid { get; set; }
        [Column("name")] public string Name { get; set; } = string.Empty;
        /// <summary>Pay for a full day. A half day pays half.</summary>
        [Column("daily_rate")] public double DailyRate { get; set; }
        [Column("is_archived")] public bool IsArchived { get; set; }
    }

    [Table("work_days")]
    public class WorkDay : BaseModel
    {
        [PrimaryKey("guid", true)] public Guid Guid { get; set; } = Guid.NewGuid();
        [Column("owner_guid")] public Guid OwnerGuid { get; set; }
        [Column("employee_id")] public Guid EmployeeId { get; set; }
        /// <summary>yyyy-MM-dd. Kept as text so no timezone conversion can move it to the day before.</summary>
        [Column("date")] public string Day { get; set; } = string.Empty;
        [Newtonsoft.Json.JsonIgnore] public DateTime Date => DateTime.ParseExact(Day[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        public static string DayKey(DateTime d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        [Column("kind")] public string Kind { get; set; } = "full"; // "full" or "half"
        /// <summary>Daily rate when the day was marked.</summary>
        [Column("rate")] public double Rate { get; set; }
        [Column("amount")] public double Amount { get; set; }
        /// <summary>The OPEX expense this day was paid in; null while unpaid.</summary>
        [Column("paid_opex_id")] public Guid? PaidOpexId { get; set; }

        [Newtonsoft.Json.JsonIgnore] public bool IsPaid => PaidOpexId != null;

        public static double AmountFor(string kind, double rate) => Math.Round(kind == "half" ? rate / 2 : rate, 2);
    }

    [Table("stock_purchases")]
    public class StockPurchase : BaseModel
    {
        [PrimaryKey("guid", true)] public Guid Guid { get; set; } = Guid.NewGuid();
        [Column("owner_guid")] public Guid OwnerGuid { get; set; }
        [Column("item_kind")] public string ItemKind { get; set; } = "ingredient";
        [Column("item_id")] public Guid ItemId { get; set; }
        [Column("item_name")] public string ItemName { get; set; } = string.Empty;
        [Column("quantity")] public double Quantity { get; set; }
        [Column("total_cost")] public double TotalCost { get; set; }
        [Column("supplier")] public string Supplier { get; set; } = string.Empty;
        [Column("note")] public string Note { get; set; } = string.Empty;
        [Column("date")] public DateTime Date { get; set; } = DateTime.Now;
    }
}
