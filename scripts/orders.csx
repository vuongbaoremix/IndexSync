// ─── orders.csx ──────────────────────────────────────
// Biến "doc" được inject sẵn: Dictionary<string, object?>
// Return doc = index, return null = skip

// Tính field mới
var qty = Convert.ToDecimal(doc.GetValueOrDefault("Quantity", 0));
var price = Convert.ToDecimal(doc.GetValueOrDefault("UnitPrice", 0));
doc["TotalAmount"] = qty * price;

// Normalize text
if (doc["CustomerName"] is string name)
    doc["CustomerName"] = name.Trim();

// Status mapping
doc["StatusText"] = Convert.ToInt32(doc.GetValueOrDefault("Status", -1)) switch
{
    0 => "Pending",
    1 => "Processing",
    2 => "Complete",
    _ => "Unknown"
};

// SearchText cho full-text search
doc["SearchText"] = string.Join(" ",
    new[] { "CustomerName", "ProductName", "OrderCode" }
    .Select(k => doc.GetValueOrDefault(k)?.ToString())
    .Where(v => !string.IsNullOrEmpty(v)));

// Skip disabled records
if (Convert.ToBoolean(doc.GetValueOrDefault("Disabled", false)))
    return null;

return doc;
