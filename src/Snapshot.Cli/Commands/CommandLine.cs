namespace Snapshot.Cli.Commands;

internal sealed class CommandLine
{
    private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase)
    {
        "verbose", "headed", "with-deps", "netlify", "preserve-partial", "no-root-gateway",
        "no-case-aliases", "no-missing-prefix-gateways", "no-processing", "no-minify", "no-minify-html",
        "keep-html-comments", "no-minify-inline-json", "no-minify-inline-css", "manifest", "tree", "overwrite", "no-atomic"
    };
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "output", "target-filesystem", "route", "route-discovery", "case-alias-strategy", "maximum-aliases-per-route",
        "startup-timeout", "route-timeout", "watchdog-timeout", "retries", "concurrency", "browser-install-mode",
        "browser-executable", "report", "canonical-policy", "file", "content-validation", "host-concurrency",
        "compression"
    };
    private readonly List<string> _positionals = [];
    private readonly Dictionary<string, List<string?>> _options = new(StringComparer.OrdinalIgnoreCase);

    public CommandLine(IEnumerable<string> args)
    {
        var values = args.ToArray();
        for (var index = 0; index < values.Length; index++)
        {
            var value = values[index];
            if (value == "--")
            {
                _positionals.AddRange(values[(index + 1)..]);
                break;
            }
            if (!value.StartsWith("--", StringComparison.Ordinal))
            {
                _positionals.Add(value);
                continue;
            }

            var equals = value.IndexOf('=', StringComparison.Ordinal);
            string name;
            string? optionValue;
            if (equals >= 0)
            {
                name = value[2..equals];
                optionValue = value[(equals + 1)..];
            }
            else
            {
                name = value[2..];
                optionValue = !Flags.Contains(name) && index + 1 < values.Length && !values[index + 1].StartsWith("--", StringComparison.Ordinal)
                    ? values[++index]
                    : null;
            }

            if (Flags.Contains(name))
            {
                if (optionValue is not null)
                {
                    throw new ArgumentException($"--{name} is a flag and does not take a value.");
                }
            }
            else if (!ValueOptions.Contains(name))
            {
                throw new ArgumentException($"Unknown option '--{name}'. Run 'snapshot help' for supported options.");
            }
            else if (string.IsNullOrEmpty(optionValue))
            {
                throw new ArgumentException($"--{name} requires a value.");
            }

            if (!_options.TryGetValue(name, out var entries))
            {
                entries = [];
                _options[name] = entries;
            }
            entries.Add(optionValue);
        }

        // Validate numeric options even when they are supplied to a command that
        // would otherwise ignore them; malformed input must not become a default.
        foreach (var name in new[] { "retries", "concurrency", "maximum-aliases-per-route", "host-concurrency" })
        {
            _ = GetInt(name);
        }
        foreach (var name in new[] { "startup-timeout", "route-timeout", "watchdog-timeout" })
        {
            _ = GetDouble(name);
        }
    }

    public IReadOnlyList<string> Positionals => _positionals;
    public bool Has(string name) => _options.ContainsKey(name);
    public string? Get(string name) => _options.TryGetValue(name, out var values) ? values.LastOrDefault() : null;
    public IReadOnlyList<string> GetMany(string name) => _options.TryGetValue(name, out var values) ? values.Where(static value => value is not null).Cast<string>().ToArray() : [];
    public int? GetInt(string name)
    {
        if (!Has(name)) return null;
        if (!int.TryParse(Get(name), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ||
            value < (name.Equals("maximum-aliases-per-route", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            throw new ArgumentException($"--{name} requires a valid {(name.Equals("maximum-aliases-per-route", StringComparison.OrdinalIgnoreCase) ? "non-negative" : "positive")} integer.");
        }
        return value;
    }

    public double? GetDouble(string name)
    {
        if (!Has(name)) return null;
        if (!double.TryParse(Get(name), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value) || value <= 0 || value >= TimeSpan.MaxValue.TotalSeconds)
        {
            throw new ArgumentException($"--{name} requires a finite positive number of seconds within the supported duration range.");
        }
        return value;
    }
}
