// Report.cs - 极简有序 JSON 写入器（复现 Python json.dumps(indent=1, ensure_ascii=False) 的字段顺序与格式，便于两侧 diff）。
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace PortableLethe.Shim.Metadata
{
    /// <summary>保序对象节点（可覆盖已有键的值，用于复现 Python 先生成后改写的顺序）。</summary>
    public sealed class JObj
    {
        private readonly List<KeyValuePair<string, object>> _items = new List<KeyValuePair<string, object>>();

        public JObj Add(string key, object value)
        {
            _items.Add(new KeyValuePair<string, object>(key, value));
            return this;
        }

        /// <summary>替换已存在键的值（保持原位置）；不存在则追加。</summary>
        public JObj Set(string key, object value)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i].Key == key)
                {
                    _items[i] = new KeyValuePair<string, object>(key, value);
                    return this;
                }
            }
            return Add(key, value);
        }

        public object Get(string key)
        {
            foreach (var kv in _items) if (kv.Key == key) return kv.Value;
            return null;
        }

        public IReadOnlyList<KeyValuePair<string, object>> Items { get { return _items; } }
    }

    public static class Json
    {
        public static string Dump(object value)
        {
            var sb = new StringBuilder();
            Write(sb, value, 0);
            return sb.ToString();
        }

        private static void Write(StringBuilder sb, object v, int indent)
        {
            if (v == null) { sb.Append("null"); return; }
            if (v is string s) { WriteString(sb, s); return; }
            if (v is bool b) { sb.Append(b ? "true" : "false"); return; }
            if (v is JObj o) { WriteObject(sb, o, indent); return; }
            if (v is IDictionary dict) { WriteDict(sb, dict, indent); return; }
            if (v is IEnumerable list) { WriteArray(sb, list, indent); return; }
            if (v is double d) { sb.Append(FormatDouble(d)); return; }
            if (v is float f) { sb.Append(FormatDouble(f)); return; }
            if (v is ulong ul) { sb.Append(ul.ToString(CultureInfo.InvariantCulture)); return; }
            if (v is int || v is long || v is short || v is byte || v is uint || v is ushort || v is sbyte)
            { sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); return; }
            WriteString(sb, v.ToString());
        }

        private static string FormatDouble(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return "null";
            string t = d.ToString("R", CultureInfo.InvariantCulture);
            if (t.IndexOf('.') < 0 && t.IndexOf('E') < 0 && t.IndexOf('e') < 0) t += ".0";
            return t;
        }

        private static void WriteObject(StringBuilder sb, JObj o, int indent)
        {
            if (o.Items.Count == 0) { sb.Append("{}"); return; }
            sb.Append("{");
            bool first = true;
            foreach (var kv in o.Items)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append("\n").Append(Spaces(indent + 1));
                WriteString(sb, kv.Key);
                sb.Append(": ");
                Write(sb, kv.Value, indent + 1);
            }
            sb.Append("\n").Append(Spaces(indent)).Append("}");
        }

        private static void WriteDict(StringBuilder sb, IDictionary d, int indent)
        {
            if (d.Count == 0) { sb.Append("{}"); return; }
            sb.Append("{");
            bool first = true;
            foreach (DictionaryEntry e in d)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append("\n").Append(Spaces(indent + 1));
                WriteString(sb, Convert.ToString(e.Key, CultureInfo.InvariantCulture));
                sb.Append(": ");
                Write(sb, e.Value, indent + 1);
            }
            sb.Append("\n").Append(Spaces(indent)).Append("}");
        }

        private static void WriteArray(StringBuilder sb, IEnumerable list, int indent)
        {
            var body = new StringBuilder();
            bool any = false;
            foreach (var item in list)
            {
                if (any) body.Append(",");
                any = true;
                body.Append("\n").Append(Spaces(indent + 1));
                Write(body, item, indent + 1);
            }
            if (!any) { sb.Append("[]"); return; }
            sb.Append("[").Append(body).Append("\n").Append(Spaces(indent)).Append("]");
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private static string Spaces(int n) { return new string(' ', n); }
    }
}
