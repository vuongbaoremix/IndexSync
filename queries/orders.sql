-- IndexSync: Orders sync query (datetime watermark)
-- System provides: @watermark_from, @watermark_to, @offset, @fetch

SELECT 
    o.Id,
    o.OrderCode,
    o.OrderDate,
    o.Status,
    o.UpdatedTime,
    o.Disabled,
    c.CustomerName,
    c.Email,
    c.Phone,
    p.ProductName,
    p.Category,
    p.Brand,
    od.Quantity,
    od.UnitPrice
FROM Orders o WITH(NOLOCK)
INNER JOIN Customers c WITH(NOLOCK) ON o.CustomerId = c.Id
INNER JOIN OrderDetails od WITH(NOLOCK) ON o.Id = od.OrderId
INNER JOIN Products p WITH(NOLOCK) ON od.ProductId = p.Id
WHERE o.UpdatedTime > @watermark_from
  AND o.UpdatedTime <= @watermark_to
ORDER BY o.UpdatedTime ASC
OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY
OPTION(RECOMPILE)
