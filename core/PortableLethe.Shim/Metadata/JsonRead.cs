// JsonRead.cs - 极简 JSON 取值（避免对 System.Text.Json 的版本/加载假设，shim 侧必须万无一失）。
using System;
using System.Collections.Generic;

namespace PortableLethe.Shim.Metadata
{
    public static class JsonRead
    {
        public static string GetString(string text, string key)
        {
            int i = FindKey(text, key);
            if (i < 0) return null;
            int c = text.IndexOf(':', i);
            if (c < 0) return null;
            int j = c + 1;
            while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
            if (j >= text.Length || text[j] != '"') return null;
            var sb = new System.Text.StringBuilder();
            for (int k = j + 1; k < text.Length; k++)
            {
                char ch = text[k];
                if (ch == '\\' && k + 1 < text.Length)
                {
                    char nx = text[++k];
                    switch (nx)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        default: sb.Append(nx); break;
                    }
                    continue;
                }
                if (ch == '"') break;
                sb.Append(ch);
            }
            return sb.ToString();
        }

        public static long? GetNumber(string text, string key)
        {
            int i = FindKey(text, key);
            if (i < 0) return null;
            int c = text.IndexOf(':', i);
            if (c < 0) return null;
            int j = c + 1;
            while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
            int k = j;
            if (k < text.Length && (text[k] == '-' || text[k] == '+')) k++;
            while (k < text.Length && char.IsDigit(text[k])) k++;
            if (k == j) return null;
            return long.Parse(text.Substring(j, k - j));
        }

        public static List<string> GetStringArray(string text, string key)
        {
            var outp = new List<string>();
            int i = FindKey(text, key);
            if (i < 0) return outp;
            int c = text.IndexOf(':', i);
            int a = c < 0 ? -1 : text.IndexOf('[', c);
            if (a < 0) return outp;
            int e = text.IndexOf(']', a);
            if (e < 0) return outp;
            string body = text.Substring(a + 1, e - a - 1);
            int pos = 0;
            while (true)
            {
                int q1 = body.IndexOf('"', pos);
                if (q1 < 0) break;
                int q2 = q1 + 1;
                var sb = new System.Text.StringBuilder();
                while (q2 < body.Length)
                {
                    if (body[q2] == '\\' && q2 + 1 < body.Length) { sb.Append(body[q2 + 1]); q2 += 2; continue; }
                    if (body[q2] == '"') break;
                    sb.Append(body[q2]); q2++;
                }
                outp.Add(sb.ToString());
                pos = q2 + 1;
            }
            return outp;
        }

        /// <summary>取嵌套对象（首层键）的原始文本；找不到返回 null。</summary>
        public static string GetObjectText(string text, string key)
        {
            int i = FindKey(text, key);
            if (i < 0) return null;
            int c = text.IndexOf(':', i);
            if (c < 0) return null;
            int a = text.IndexOf('{', c);
            if (a < 0) return null;
            int depth = 0;
            for (int k = a; k < text.Length; k++)
            {
                if (text[k] == '{') depth++;
                else if (text[k] == '}')
                {
                    depth--;
                    if (depth == 0) return text.Substring(a, k - a + 1);
                }
            }
            return null;
        }

        private static int FindKey(string text, string key)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            return text.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
        }
    }
}
