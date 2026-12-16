using System;
using Newtonsoft.Json;
using Supabase.Postgrest.Attributes;
using Supabase.Postgrest.Models;

namespace InventoryPlus.Models
{
    [Table("sales")]
    public class Sale : BaseModel
    {
        [PrimaryKey("guid", true)]
        public Guid Guid { get; set; } = Guid.NewGuid();

        [Column("owner_guid")]
        public Guid OwnerId { get; set; }

        [Column("product_id")]
        public Guid ProductId { get; set; }

        [Column("product_name")]
        public string ProductName { get; set; } = string.Empty;

        [Column("quantity_sold")]
        public int QuantitySold { get; set; }

        [Column("total_amount")]
        public double TotalAmount { get; set; }

        [Column("tax_amount")]
        public double TaxAmount { get; set; }

        [Column("profit_amount")]
        public double ProfitAmount { get; set; }

        [Column("date")]
        public DateTime Date { get; set; } = DateTime.Now;

        [Column("note")]
        public string Note { get; set; } = string.Empty;

        [Column("payment_method")]
        public string PaymentMethod { get; set; } = "Cash";

        [Column("is_voided")]
        public bool IsVoided { get; set; } = false;

        [Column("customer_name")]
        public string CustomerName { get; set; } = string.Empty;

        [Column("discount_amount")]
        public double DiscountAmount { get; set; }

        [Column("discount_type")]
        public string DiscountType { get; set; } = "None"; // cart-level input: "None", "Percentage", "Fixed"

        /// <summary>All lines of one cart share this. Null on sales made before transactions existed.</summary>
        [Column("transaction_id")]
        public Guid? TransactionId { get; set; }

        /// <summary>Null until the server assigns it (old sales, or a sale still waiting to sync).</summary>
        [Column("receipt_no")]
        public int? ReceiptNo { get; set; }

        [Column("unit_price")]
        public double? UnitPrice { get; set; }

        [Column("cashier_name")]
        public string CashierName { get; set; } = string.Empty;

        /// <summary>Set on return lines: the sale line being returned. Return lines have negative quantity and amounts.</summary>
        [Column("refund_of")]
        public Guid? RefundOf { get; set; }

        /// <summary>Groups lines into one receipt; old single-line sales are their own transaction.</summary>
        [JsonIgnore]
        public Guid TxKey => TransactionId ?? Guid;

        [JsonIgnore]
        public bool IsRefund => QuantitySold < 0;
    }
}
