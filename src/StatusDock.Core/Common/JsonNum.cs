namespace StatusDock.Core.Common;

public static class JsonNum
{
    /// <summary>Read a number from any numeric JsonValue (parsed or constructed from int/long/double/decimal).</summary>
    public static bool TryGet(System.Text.Json.Nodes.JsonNode? node, out double value)
    {
        value = 0;
        if (node is not System.Text.Json.Nodes.JsonValue v) return false;
        if (v.TryGetValue<double>(out value)) return true;
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<decimal>(out var m)) { value = (double)m; return true; }
        if (v.TryGetValue<float>(out var f)) { value = f; return true; }
        return false;
    }
}
