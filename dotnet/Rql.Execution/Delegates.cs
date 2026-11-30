using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Rql.Execution
{
    /// <summary>The text of a delegate (spec §6): what it calls, "Door.Open", and how many more it does; never what they hold.</summary>
    internal static class Delegates
    {
        // <Start>b__0_1 is a lambda in Start, <Start>g__Step|0_1 its local function Step.
        private static readonly Regex Generated = new Regex(@"^<(?<in>[^>]*)>(?:g__(?<local>\w+)\||b__)", RegexOptions.CultureInvariant);

        public static string Text(Delegate d)
        {
            try
            {
                var all = d.GetInvocationList();
                var method = all[0].Method;
                var type = method.DeclaringType;
                while (type?.DeclaringType != null && type.Name.StartsWith("<", StringComparison.Ordinal)) type = type.DeclaringType;
                var name = method.Name;
                if (Generated.Match(name) is { Success: true } m)
                    name = m.Groups["local"].Success ? m.Groups["local"].Value : (m.Groups["in"].Value is { Length: > 0 } outer ? outer + "." : "") + "lambda";
                var text = type == null ? name : TypeModel.ShortName(type) + "." + name;
                return all.Length == 1 ? text : text + " +" + (all.Length - 1).ToString(CultureInfo.InvariantCulture);
            }
            // A method the runtime has no metadata of (stripped code).
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return TypeModel.FriendlyName(d.GetType()); }
        }
    }
}
