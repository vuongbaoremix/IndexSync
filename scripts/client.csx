using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Globalization;
using System.Text;
using System.Net;

var newDoc = CreateDoc();
var policy = JsonNamingPolicy.CamelCase;

foreach (var kvp in doc)
{
    var key = kvp.Key;
    var value = kvp.Value;
    var camelKey = policy.ConvertName(key);

    try
    {
        if (key == "InternalID")
        {
            var strVal = value?.ToString();
            newDoc[camelKey] = string.IsNullOrEmpty(strVal) 
                ? null 
                : Encoding.UTF8.GetString(Convert.FromBase64String(strVal));
        }
        else if (key == "IPv4")
        {
            var strVal = value?.ToString();
            newDoc[camelKey] = string.IsNullOrEmpty(strVal)
                ? null
                : new IPAddress(Convert.FromBase64String(strVal)).ToString();
        }
        else if (key == "FirstConnectedTime" || key == "ConnectedTime" || key == "DisconnectedTime")
        {
            var strVal = value?.ToString();
            if (!string.IsNullOrEmpty(strVal) && DateTime.TryParseExact(strVal, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                newDoc[camelKey] = dt;
            }
            else
            {
                newDoc[camelKey] = null;
            }
        }
        else if (key == "CategoryIDs" || key == "UsersFavorite")
        {
            var strVal = value?.ToString();
            if (string.IsNullOrEmpty(strVal))
            {
                newDoc[camelKey] = new List<int>();
            }
            else
            {
                newDoc[camelKey] = strVal.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                         .Select(x => int.TryParse(x.Trim(), out var parsed) ? parsed : (int?)null)
                                         .Where(x => x.HasValue)
                                         .Select(x => x.Value)
                                         .ToList();
            }
        }
        else if (key == "Props")
        {
            var strVal = value?.ToString();
            if (string.IsNullOrEmpty(strVal))
            {
                newDoc[camelKey] = new Dictionary<string, string>();
            }
            else
            {
                var propsList = JsonSerializer.Deserialize<List<ClientProp>>(strVal, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                var dict = new Dictionary<string, string>();
                if (propsList != null)
                {
                    foreach (var p in propsList)
                    {
                        if (!string.IsNullOrEmpty(p.Name) && !dict.ContainsKey(p.Name))
                        {
                            dict[p.Name] = p.Value;
                        }
                    }
                }
                newDoc[camelKey] = dict;
            }
        }
        else
        {
            // Default mapping
            newDoc[camelKey] = value;
        }
    }
    catch (Exception ex)
    {
        log($"Error processing key {key}: {ex.Message}");
        newDoc[camelKey] = null; // fallback to null on parsing error
    }
}

return newDoc;

// Helper class for deserializing Props
public class ClientProp
{
    public string Name { get; set; }
    public string Value { get; set; }
}
