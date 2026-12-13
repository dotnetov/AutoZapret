using System.Text;

namespace AutoZapret.Infrastructure;

internal static class WindowsCommandLineTokenizer
{
    public static IReadOnlyList<string> Tokenize(string commandLine)
    {
        var result = new List<string>();
        var token = new StringBuilder();
        var inQuotes = false;
        var backslashes = 0;

        for (var i = 0; i < commandLine.Length; i++)
        {
            var c = commandLine[i];
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                token.Append('\\', backslashes / 2);
                if (backslashes % 2 == 0)
                    inQuotes = !inQuotes;
                else
                    token.Append('"');
                backslashes = 0;
                continue;
            }

            if (backslashes > 0)
            {
                token.Append('\\', backslashes);
                backslashes = 0;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (token.Length > 0)
                {
                    result.Add(token.ToString());
                    token.Clear();
                }
            }
            else
            {
                token.Append(c);
            }
        }

        if (inQuotes) throw new InvalidDataException("Незакрытая кавычка в команде стратегии.");
        if (backslashes > 0) token.Append('\\', backslashes);
        if (token.Length > 0) result.Add(token.ToString());
        return result;
    }
}

