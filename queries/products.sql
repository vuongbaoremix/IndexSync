-- IndexSync: Products sync query (int64 watermark)
-- System provides: @watermark_from, @watermark_to, @offset, @fetch
-- For int64 watermarks, @watermark_to is set to max value (effectively unbounded)
SELECT p.ProductId,
    p.ProductName,
    p.Category,
    p.Brand,
    p.Price,
    p.Description,
    p.Sequence,
    p.Disabled
FROM Products p WITH(NOLOCK)
WHERE p.Sequence > @watermark_from
ORDER BY p.Sequence ASC OFFSET @offset ROWS FETCH NEXT @fetch ROWS ONLY OPTION(RECOMPILE)