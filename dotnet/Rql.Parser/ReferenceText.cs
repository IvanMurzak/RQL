using System;

namespace Rql.Parsing
{
    /// <summary>
    /// The text results show an object as (spec §7 "References as text"): <c>Enemy#12</c>, <c>Enemy@3</c>, <c>Enemy#12(Goblin)</c>. A value
    /// (<see cref="RqlParser.ParseValue"/>) may hold it where it would hold <c>ref("Enemy#12")</c>.
    /// </summary>
    public static class ReferenceText
    {
        /// <summary>The reference at <paramref name="start"/> of a text and where it ends with its name; false: there is none.</summary>
        public static bool TryRead(string text, int start, out string reference, out int end, out bool named)
        {
            reference = "";
            named = false;
            end = start;
            int n = text.Length, i = start;
            if (i >= n || !Lexer.IsIdentStart(text[i])) return false;
            while (i < n && (Lexer.IsIdentStart(text[i]) || Lexer.IsDigit(text[i]) || text[i] == '.')) i++;
            if (i >= n || (text[i] != '#' && text[i] != '@')) return false;
            bool handle = text[i++] == '@';
            int id = i;
            while (i < n && (handle ? Lexer.IsDigit(text[i]) : IsIdPart(text[i]))) i++;
            if (i == id) return false;
            reference = text.Substring(start, i - start);
            end = i;
            if (i >= n || text[i] != '(') return i >= n || char.IsWhiteSpace(text[i]) || Closes(text[i]);
            end = NameEnd(text, i + 1);
            return named = end > 0;
        }

        /// <summary>The whole text as a reference.</summary>
        public static bool TryParse(string text, out string reference, out bool named)
        {
            text = text.Trim();
            return TryRead(text, 0, out reference, out int end, out named) && end == text.Length;
        }

        /// <summary>The type a text names if it is a reference: what stands before its <c>#</c> or <c>@</c>; null: it is none. Ids may hold anything.</summary>
        public static string? TypeOf(string text)
        {
            text = text.Trim();
            if (text.Length == 0 || !Lexer.IsIdentStart(text[0])) return null;
            int mark = text.IndexOfAny(new[] { '#', '@' }), depth = 0;
            if (mark < 0 || mark == text.Length - 1 || (text[mark] == '@' && !Lexer.IsDigit(text[mark + 1]))) return null;
            for (int i = 0; i < mark; i++)
            {
                if (text[i] == '<') depth++;
                else if (text[i] == '>') depth--;
                else if (depth == 0 && (char.IsWhiteSpace(text[i]) || !(char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '.'))) return null;
            }
            return text.Substring(0, mark);
        }

        /// <summary>A reference as a value reads it back; <c>ref("…")</c> when its own text would not.</summary>
        public static string Show(string reference, string? name, Func<string, string> quote)
        {
            foreach (var shown in name == null ? new[] { reference } : new[] { reference + "(" + name + ")", reference + "(" + quote(name) + ")" })
                if (shown.IndexOf('\n') < 0 && TryRead(shown + ",", 0, out var read, out int end, out _) && end == shown.Length && read == reference) return shown;
            return "ref(" + quote(reference) + ")";
        }

        private static bool IsIdPart(char c) => !char.IsWhiteSpace(c) && !char.IsControl(c) && "(){}[],;|\"'`…".IndexOf(c) < 0;

        private static bool Closes(char c) => c == ',' || c == '}' || c == ']' || c == ')';

        // Where the name in parentheses ends: a quoted one, else at the parenthesis that closes the first one and is followed by what
        // may follow a value.
        private static int NameEnd(string text, int i)
        {
            int n = text.Length;
            if (i < n && text[i] == '"')
            {
                try { i = Lexer.ReadString(text, i, out _); }
                catch (RqlException) { return 0; }
                return i < n && text[i] == ')' ? i + 1 : 0;
            }
            for (int depth = 0; i < n && text[i] != '\n'; i++)
            {
                if (text[i] == '(') depth++;
                else if (text[i] == ')' && depth > 0) depth--;
                else if (text[i] == ')')
                {
                    int next = i + 1;
                    while (next < n && char.IsWhiteSpace(text[next])) next++;
                    if (next >= n || Closes(text[next])) return i + 1;
                }
            }
            return 0;
        }
    }
}
