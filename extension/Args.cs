using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VegasMcpBridge
{
    // Typed access to a request's JSON args.
    sealed class Args
    {
        readonly Dictionary<string, object> d;
        public Args(Dictionary<string, object> d) { this.d = d ?? new Dictionary<string, object>(); }

        public bool Has(string k) => d.TryGetValue(k, out var v) && v != null;
        public object Raw(string k) => d.TryGetValue(k, out var v) ? v : null;

        public int? OptInt(string k) => Has(k) ? Convert.ToInt32(d[k], CultureInfo.InvariantCulture) : (int?)null;
        public double? OptDouble(string k) => Has(k) ? Convert.ToDouble(d[k], CultureInfo.InvariantCulture) : (double?)null;
        public bool? OptBool(string k) => Has(k) ? Convert.ToBoolean(d[k], CultureInfo.InvariantCulture) : (bool?)null;
        public string Str(string k) => Has(k) ? Convert.ToString(d[k], CultureInfo.InvariantCulture) : null;

        public int Int(string k) => OptInt(k) ?? throw Missing(k);
        public double Double(string k) => OptDouble(k) ?? throw Missing(k);
        public string ReqStr(string k) => Str(k) ?? throw Missing(k);
        public bool Bool(string k, bool fallback) => OptBool(k) ?? fallback;

        public Dictionary<string, object> Dict(string k) => Raw(k) as Dictionary<string, object> ?? new Dictionary<string, object>();
        public List<object> List(string k) => Raw(k) is IEnumerable e && !(Raw(k) is string) ? e.Cast<object>().ToList() : new List<object>();
        public List<Args> Objects(string k) => List(k).Select(o => new Args(o as Dictionary<string, object>)).ToList();

        static ArgumentException Missing(string k) => new ArgumentException($"'{k}' is required.");
    }
}
