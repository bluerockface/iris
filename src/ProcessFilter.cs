using System.Globalization;

namespace Iris.Cushty;

internal sealed class ProcessFilter
{
    private readonly Predicate<ProcessRow>[] _terms;
    public string Query { get; }

    public ProcessFilter(string query)
    {
        Query = query;
        _terms = Array.ConvertAll(query.Split(' ', StringSplitOptions.RemoveEmptyEntries), ParseTerm);
    }

    public bool Matches(ProcessRow row)
    {
        foreach (var term in _terms)
        {
            if (!term(row))
            {
                return false;
            }
        }

        return true;
    }

    private static Predicate<ProcessRow> ParseTerm(string token)
    {
        // Incomplete numeric filters are ignored while the user is typing.
        if (token.StartsWith("cpu>", StringComparison.OrdinalIgnoreCase))
        {
            return float.TryParse(token.AsSpan(4), NumberStyles.Float, CultureInfo.InvariantCulture, out float cpu) &&
                float.IsFinite(cpu)
                ? row => row.CpuPercent > cpu : static _ => true;
        }

        if (token.StartsWith("gpu>", StringComparison.OrdinalIgnoreCase))
        {
            return float.TryParse(token.AsSpan(4), NumberStyles.Float, CultureInfo.InvariantCulture, out float gpu) &&
                float.IsFinite(gpu)
                ? row => row.GpuPercent > gpu : static _ => true;
        }

        if (token.StartsWith("mem>", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> value = token.AsSpan(4);
            int multiplier = value.EndsWith("gb", StringComparison.OrdinalIgnoreCase) ? 1 << 30
                : value.EndsWith("mb", StringComparison.OrdinalIgnoreCase) ? 1 << 20
                : value.EndsWith("kb", StringComparison.OrdinalIgnoreCase) ? 1 << 10
                : 1;
            if (multiplier > 1)
            {
                value = value[..^2];
            }

            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount) ||
                !double.IsFinite(amount))
            {
                return static _ => true;
            }

            double bytes = amount * multiplier;
            return row => row.MemoryBytes > bytes;
        }

        if (token.StartsWith("pid:", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(token.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                ? row => row.Pid == pid : static _ => true;
        }

        if (token.StartsWith("status:", StringComparison.OrdinalIgnoreCase))
        {
            string status = token[7..];
            return row => row.Status.Contains(status, StringComparison.OrdinalIgnoreCase);
        }

        if (token.All(char.IsAsciiDigit))
        {
            return row => row.Name.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                row.Pid.ToString().Contains(token, StringComparison.Ordinal);
        }

        return row => row.Name.Contains(token, StringComparison.OrdinalIgnoreCase);
    }
}
