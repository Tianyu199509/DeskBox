using System.Security.Cryptography;

namespace DeskBox.Services;

internal static class WidgetPasswordGenerator
{
    // Keep ambiguous characters out. Rejection sampling gives each allowed
    // 20-character string the same chance without fixed positions per class.
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Digits = "23456789";
    private const string Symbols = "!@#$%&*+-_=";

    internal static string Create()
    {
        while (true)
        {
            string value = RandomNumberGenerator.GetString(Upper + Lower + Digits + Symbols, 20);
            if (value.AsSpan().IndexOfAny(Upper) >= 0 && value.AsSpan().IndexOfAny(Lower) >= 0 &&
                value.AsSpan().IndexOfAny(Digits) >= 0 && value.AsSpan().IndexOfAny(Symbols) >= 0)
                return value;
        }
    }
}
