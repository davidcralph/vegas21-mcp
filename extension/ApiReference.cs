using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ScriptPortal.Vegas;

namespace VegasMcpBridge
{
    // Live reference for the VEGAS scripting API (and the Mcp helpers), read by reflection from the installed
    // ScriptPortal.Vegas.dll, so execute_csharp scripts can be written against what actually exists.
    static class ApiReference
    {
        const BindingFlags Public = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

        static readonly Lazy<Type[]> Types = new Lazy<Type[]>(() =>
            typeof(Vegas).Assembly.GetExportedTypes()
                .Concat(new[] { typeof(Mcp) })
                .Where(t => !t.IsNested || t.IsNestedPublic)
                .OrderBy(t => t.Name).ToArray());

        public static object Run(Args a)
        {
            if (a.Has("type")) return Describe(a.Str("type"), a.Bool("inherited", true));
            if (a.Has("query")) return Search(a.Str("query"), a.OptInt("limit") ?? 80);
            throw new ArgumentException("Give `type` (a type name, e.g. VideoEvent) or `query` (text to search for).");
        }

        static object Search(string q, int limit)
        {
            var hits = new List<string>();
            int total = 0;
            void Add(string s) { total++; if (hits.Count < limit) hits.Add(s); }
            foreach (var t in Types.Value)
            {
                if (t.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) Add($"{Kind(t)} {Name(t)}");
                if (t.IsEnum)
                {
                    foreach (var n in Enum.GetNames(t).Where(n => n.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                        Add($"enum value {t.Name}.{n}");
                    continue;
                }
                foreach (var m in t.GetMembers(Public | BindingFlags.DeclaredOnly).Where(m => !IsAccessor(m) && m.MemberType != MemberTypes.Constructor))
                    if (m.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) Add($"{t.Name}.{Signature(m)}");
            }
            return new Dictionary<string, object> { { "total", total }, { "matches", hits },
                { "hint", "Call again with type=<name> for a type's full member list." } };
        }

        static object Describe(string name, bool inherited)
        {
            var t = Types.Value.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)
                                                  || string.Equals(x.FullName, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"No API type named '{name}'. Use query to search.");
            var d = new Dictionary<string, object> { { "type", Name(t) }, { "kind", Kind(t) }, { "namespace", t.Namespace } };
            if (t.IsEnum) { d["values"] = Enum.GetNames(t).ToList(); return d; }
            if (t.BaseType != null && t.BaseType != typeof(object) && t.BaseType != typeof(ValueType)) d["base"] = Name(t.BaseType);
            var ifaces = t.GetInterfaces().Where(i => i.Namespace == t.Namespace || i.Name.StartsWith("IEnumerable") || i.Name.StartsWith("IList") || i.Name == "IDisposable").Select(Name).ToList();
            if (ifaces.Count > 0) d["interfaces"] = ifaces;

            var flags = Public | (inherited ? 0 : BindingFlags.DeclaredOnly);
            var members = t.GetMembers(flags).Where(m => m.DeclaringType != typeof(object) && !IsAccessor(m)).ToList();
            string Owner(MemberInfo m) => m.DeclaringType == t ? "" : $"  [from {m.DeclaringType.Name}]";
            List<string> Of(MemberTypes k) => members.Where(m => m.MemberType == k).Select(m => Signature(m) + Owner(m)).Distinct().ToList();

            d["constructors"] = t.GetConstructors().Select(c => Signature(c)).ToList();
            d["properties"] = Of(MemberTypes.Property);
            d["fields"] = Of(MemberTypes.Field);
            d["methods"] = Of(MemberTypes.Method);
            d["events"] = Of(MemberTypes.Event);
            foreach (var k in d.Keys.ToList()) if (d[k] is List<string> l && l.Count == 0) d.Remove(k);
            return d;
        }

        static bool IsAccessor(MemberInfo m) => m is MethodInfo mi && mi.IsSpecialName && !mi.Name.StartsWith("op_");

        static string Kind(Type t) => t.IsEnum ? "enum" : t.IsInterface ? "interface" : t.IsValueType ? "struct" : t.IsAbstract && t.IsSealed ? "static class" : "class";

        static string Signature(MemberInfo m)
        {
            switch (m)
            {
                case PropertyInfo p:
                    var acc = (p.CanRead && p.GetGetMethod() != null ? "get; " : "") + (p.CanWrite && p.GetSetMethod() != null ? "set; " : "");
                    var idx = p.GetIndexParameters();
                    var pname = idx.Length > 0 ? "this[" + string.Join(", ", idx.Select(Param)) + "]" : p.Name;
                    return $"{Name(p.PropertyType)} {pname} {{ {acc}}}";
                case FieldInfo f: return $"{(f.IsStatic ? "static " : "")}{Name(f.FieldType)} {f.Name}";
                case ConstructorInfo c: return $"new {Name(c.DeclaringType)}({string.Join(", ", c.GetParameters().Select(Param))})";
                case MethodInfo mi: return $"{(mi.IsStatic ? "static " : "")}{Name(mi.ReturnType)} {mi.Name}({string.Join(", ", mi.GetParameters().Select(Param))})";
                case EventInfo e: return $"event {Name(e.EventHandlerType)} {e.Name}";
                default: return m.Name;
            }
        }

        static string Param(ParameterInfo p) => (p.ParameterType.IsByRef ? (p.IsOut ? "out " : "ref ") : "") + Name(p.ParameterType) + " " + p.Name + (p.HasDefaultValue ? " = " + (p.DefaultValue ?? "null") : "");

        static string Name(Type t)
        {
            if (t.IsByRef) t = t.GetElementType();
            if (t == typeof(void)) return "void";
            if (t.IsArray) return Name(t.GetElementType()) + "[]";
            var n = Nullable.GetUnderlyingType(t);
            if (n != null) return Name(n) + "?";
            switch (t.FullName)
            {
                case "System.String": return "string";
                case "System.Int32": return "int";
                case "System.Int64": return "long";
                case "System.UInt32": return "uint";
                case "System.Double": return "double";
                case "System.Single": return "float";
                case "System.Boolean": return "bool";
                case "System.Object": return "object";
            }
            if (!t.IsGenericType) return t.Name;
            return t.Name.Substring(0, t.Name.IndexOf('`')) + "<" + string.Join(", ", t.GetGenericArguments().Select(Name)) + ">";
        }
    }
}
