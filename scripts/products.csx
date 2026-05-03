// ─── products.csx ────────────────────────────────────
doc["PriceFormatted"] = $"{Convert.ToDecimal(doc.GetValueOrDefault("Price", 0)):N0} VND";
doc["Slug"] = doc.GetValueOrDefault("ProductName")?.ToString()?.ToLower().Replace(" ", "-") ?? "";

if (Convert.ToBoolean(doc.GetValueOrDefault("Disabled", false)))
    return null;

return doc;
