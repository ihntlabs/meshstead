using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Auth;

public enum TotpVerifyStatus
{
    InvalidFormat = 0,
    InvalidCode = 1,
    Replayed = 2,
    Matched = 3,
}

public readonly record struct TotpVerifyOutcome(TotpVerifyStatus Status, long? MatchedStep = null)
{
    public bool IsMatch => Status == TotpVerifyStatus.Matched;
    public bool IsReplayed => Status == TotpVerifyStatus.Replayed;

    public static TotpVerifyOutcome InvalidFormat { get; } = new(TotpVerifyStatus.InvalidFormat);
    public static TotpVerifyOutcome InvalidCode { get; } = new(TotpVerifyStatus.InvalidCode);
    public static TotpVerifyOutcome Replayed(long matchedStep) => new(TotpVerifyStatus.Replayed, matchedStep);
    public static TotpVerifyOutcome Matched(long matchedStep) => new(TotpVerifyStatus.Matched, matchedStep);
}

/// <summary>
/// RFC 6238 TOTP authenticator (HMAC-SHA1, 6 digits, 30-second period, ±1 step window) with
/// unpadded RFC 4648 Base32 encoding, <c>otpauth://</c> URI formatting, constant-time code comparison,
/// and monotonic <see cref="UserTotp.LastUsedTimeStep"/> replay protection.
/// </summary>
public static class TotpAuthenticator
{
    public const int SecretByteLength = 20;
    public const int PeriodSeconds = 30;
    public const int Digits = 6;
    public const int DefaultAllowedDriftSteps = 1;

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] GenerateSecret() => RandomNumberGenerator.GetBytes(SecretByteLength);

    public static string EncodeBase32(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return "";
        }

        int charCount = (bytes.Length * 8 + 4) / 5;
        var chars = new char[charCount];
        int buffer = bytes[0];
        int nextByte = 1;
        int bitsLeft = 8;
        int charIndex = 0;

        while (charIndex < charCount)
        {
            if (bitsLeft < 5)
            {
                if (nextByte < bytes.Length)
                {
                    buffer = (buffer << 8) | bytes[nextByte++];
                    bitsLeft += 8;
                }
                else
                {
                    int pad = 5 - bitsLeft;
                    buffer <<= pad;
                    bitsLeft += pad;
                }
            }

            int value = (buffer >> (bitsLeft - 5)) & 0x1f;
            bitsLeft -= 5;
            chars[charIndex++] = Base32Alphabet[value];
        }

        return new string(chars);
    }

    public static bool TryDecodeBase32(string? input, out byte[] bytes)
    {
        if (input is null)
        {
            bytes = [];
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            bytes = [];
            return true;
        }

        int strippedLength = 0;
        Span<char> normalized = trimmed.Length <= 256 ? stackalloc char[trimmed.Length] : new char[trimmed.Length];
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == ' ' || c == '-')
            {
                continue;
            }
            normalized[strippedLength++] = char.ToUpperInvariant(c);
        }

        while (strippedLength > 0 && normalized[strippedLength - 1] == '=')
        {
            strippedLength--;
        }

        if (strippedLength == 0)
        {
            bytes = [];
            return true;
        }

        int byteCount = (strippedLength * 5) / 8;
        var result = new byte[byteCount];
        int buffer = 0;
        int bitsLeft = 0;
        int outIndex = 0;

        for (int i = 0; i < strippedLength; i++)
        {
            int val = Base32Value(normalized[i]);
            if (val < 0)
            {
                bytes = [];
                return false;
            }

            buffer = (buffer << 5) | val;
            bitsLeft += 5;

            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                result[outIndex++] = (byte)((buffer >> bitsLeft) & 0xff);
            }
        }

        // Reject invalid trailing lengths or non-zero leftover padding bits.
        int remainderBits = strippedLength * 5 % 8;
        if (remainderBits >= 5 || (bitsLeft > 0 && (buffer & ((1 << bitsLeft) - 1)) != 0))
        {
            bytes = [];
            return false;
        }

        bytes = result;
        return true;
    }

    public static string FormatSecretForDisplay(string base32)
    {
        ArgumentNullException.ThrowIfNull(base32);

        var cleaned = new StringBuilder(base32.Length);
        foreach (char c in base32)
        {
            if (!char.IsWhiteSpace(c))
            {
                cleaned.Append(char.ToUpperInvariant(c));
            }
        }

        if (cleaned.Length <= 4)
        {
            return cleaned.ToString();
        }

        var formatted = new StringBuilder(cleaned.Length + (cleaned.Length - 1) / 4);
        for (int i = 0; i < cleaned.Length; i++)
        {
            if (i > 0 && i % 4 == 0)
            {
                formatted.Append(' ');
            }
            formatted.Append(cleaned[i]);
        }

        return formatted.ToString();
    }

    public static long GetTimeStep(DateTimeOffset utcNow)
    {
        long unixSeconds = utcNow.ToUnixTimeSeconds();
        return unixSeconds >= 0
            ? unixSeconds / PeriodSeconds
            : (unixSeconds - PeriodSeconds + 1) / PeriodSeconds;
    }

    public static string ComputeCode(ReadOnlySpan<byte> secretBytes, long timeStep)
    {
        Span<byte> ascii = stackalloc byte[Digits];
        ComputeCodeAscii(secretBytes, timeStep, ascii);
        return Encoding.ASCII.GetString(ascii);
    }

    public static bool TryNormalizeCode(string? input, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            normalized = "";
            return false;
        }

        var trimmed = input.AsSpan().Trim();
        Span<char> digits = stackalloc char[Digits];
        int count = 0;

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == ' ' || c == '-')
            {
                continue;
            }

            if (c < '0' || c > '9' || count >= Digits)
            {
                normalized = "";
                return false;
            }

            digits[count++] = c;
        }

        if (count != Digits)
        {
            normalized = "";
            return false;
        }

        normalized = new string(digits);
        return true;
    }

    public static TotpVerifyOutcome Verify(
        ReadOnlySpan<byte> secretBytes,
        string? candidate,
        DateTimeOffset utcNow,
        long? lastUsedTimeStep = null,
        int allowedDriftSteps = DefaultAllowedDriftSteps)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(allowedDriftSteps);

        if (!TryNormalizeCode(candidate, out var normalized))
        {
            return TotpVerifyOutcome.InvalidFormat;
        }

        if (secretBytes.IsEmpty)
        {
            return TotpVerifyOutcome.InvalidCode;
        }

        Span<byte> candidateBytes = stackalloc byte[Digits];
        for (int i = 0; i < Digits; i++)
        {
            candidateBytes[i] = (byte)normalized[i];
        }

        long currentStep = GetTimeStep(utcNow);
        long? matchedStep = null;
        Span<byte> expectedBytes = stackalloc byte[Digits];

        // Evaluate all candidate steps without early exit (preferring 0, then -1, then +1).
        ComputeCodeAscii(secretBytes, currentStep, expectedBytes);
        if (CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes) && matchedStep is null)
        {
            matchedStep = currentStep;
        }

        for (int d = 1; d <= allowedDriftSteps; d++)
        {
            long earlierStep = currentStep - d;
            ComputeCodeAscii(secretBytes, earlierStep, expectedBytes);
            if (CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes) && matchedStep is null)
            {
                matchedStep = earlierStep;
            }

            long laterStep = currentStep + d;
            ComputeCodeAscii(secretBytes, laterStep, expectedBytes);
            if (CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes) && matchedStep is null)
            {
                matchedStep = laterStep;
            }
        }

        if (matchedStep is not { } step)
        {
            return TotpVerifyOutcome.InvalidCode;
        }

        if (lastUsedTimeStep.HasValue && step <= lastUsedTimeStep.Value)
        {
            return TotpVerifyOutcome.Replayed(step);
        }

        return TotpVerifyOutcome.Matched(step);
    }

    public static string BuildOtpAuthUri(string? issuer, string? account, string base32Secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(base32Secret);

        var cleanIssuer = SanitizeLabel(issuer, "Meshstead");
        var cleanAccount = SanitizeLabel(account, "account");
        var cleanSecret = base32Secret.Trim().Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();

        var escapedIssuer = Uri.EscapeDataString(cleanIssuer);
        var escapedAccount = Uri.EscapeDataString(cleanAccount);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"otpauth://totp/{escapedIssuer}:{escapedAccount}?secret={cleanSecret}&issuer={escapedIssuer}&algorithm=SHA1&digits={Digits}&period={PeriodSeconds}");
    }

    private static void ComputeCodeAscii(ReadOnlySpan<byte> secretBytes, long timeStep, Span<byte> destination)
    {
        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, timeStep);

        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        try
        {
            HMACSHA1.HashData(secretBytes, counterBytes, hash);

            int offset = hash[^1] & 0x0f; // low-order 4 bits of the 20th SHA-1 byte (0..15)
            int binaryCode = ((hash[offset] & 0x7f) << 24)
                           | ((hash[offset + 1] & 0xff) << 16)
                           | ((hash[offset + 2] & 0xff) << 8)
                           | (hash[offset + 3] & 0xff);
            int otp = binaryCode % 1_000_000;

            for (int i = Digits - 1; i >= 0; i--)
            {
                destination[i] = (byte)('0' + (otp % 10));
                otp /= 10;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    private static int Base32Value(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= '2' and <= '7' => 26 + (c - '2'),
        _ => -1,
    };

    private static string SanitizeLabel(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var trimmed = value.Trim();
        var sb = new StringBuilder(trimmed.Length);
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
            {
                continue;
            }
            sb.Append(c == ':' ? '-' : c);
        }

        var sanitized = sb.ToString().Trim();
        return sanitized.Length == 0 ? fallback : sanitized;
    }
}
