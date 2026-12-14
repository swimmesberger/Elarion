namespace Elarion.Generators;

/// <summary>
/// The format of an error code, as <c>ErrorCodes.IsValid</c> checks it at run time: lower-case ASCII letters, digits
/// and underscores in dot-separated segments, starting with a letter. Shared (via <c>&lt;Compile Include&gt;</c>) with
/// the generator the contracts package bundles, so both check a code the same way.
/// </summary>
internal static class ErrorCodeFormat {
    public const string Rule = "use lower-case ASCII letters, digits and underscores in dot-separated segments";

    public static bool IsValid(string code) {
        if (code.Length == 0 || code[0] < 'a' || code[0] > 'z') return false;

        var segmentStart = true;
        foreach (var character in code) {
            if (character == '.') {
                if (segmentStart) return false;

                segmentStart = true;
                continue;
            }

            if (!((character >= 'a' && character <= 'z') || (character >= '0' && character <= '9')
                  || character == '_'))
                return false;

            segmentStart = false;
        }

        return !segmentStart;
    }
}
