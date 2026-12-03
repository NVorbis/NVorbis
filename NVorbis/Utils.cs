using System;

namespace NVorbis
{
    static class Utils
    {
        // The largest float below 1.0 (since 31901ca, 2013), so converting to int16 is clean: x * 32768 stays
        // inside (-32768, 32768) and truncates to -32767..32767, where a full-scale 1.0f would give 32768 and
        // wrap. (A rounding conversion still needs x * 32767: 0.99999994f * 32768 rounds to 32768.)
        const float ClipThreshold = 0.99999994f;
        static internal int ilog(int x)
        {
            int cnt = 0;
            while (x > 0)
            {
                ++cnt;
                x >>= 1;    // this is safe because we'll never get here if the sign bit is set
            }
            return cnt;
        }

        static internal uint BitReverse(uint n)
        {
            return BitReverse(n, 32);
        }

        static internal uint BitReverse(uint n, int bits)
        {
            n = ((n & 0xAAAAAAAA) >> 1) | ((n & 0x55555555) << 1);
            n = ((n & 0xCCCCCCCC) >> 2) | ((n & 0x33333333) << 2);
            n = ((n & 0xF0F0F0F0) >> 4) | ((n & 0x0F0F0F0F) << 4);
            n = ((n & 0xFF00FF00) >> 8) | ((n & 0x00FF00FF) << 8);
            return ((n >> 16) | (n << 16)) >> (32 - bits);
        }

        static internal float ClipValue(float value, ref bool clipped)
        {
            // The lower test is negated so NaN takes it: both NaN > -t and NaN < -t are false, so the
            // straightforward pair of comparisons let NaN through, and a caller that trusts the documented
            // [-1, 1] output range (a device write, an Int16 conversion) got NaN, which a corrupt stream can
            // still produce by driving the decode math to infinity. >=, so -ClipThreshold itself is not clipped.
            // Same number of comparisons, no allocation (this is per-sample on the render path).
            if (!(value >= -ClipThreshold))
            {
                clipped = true;
                return -ClipThreshold;
            }
            if (value > ClipThreshold)
            {
                clipped = true;
                return ClipThreshold;
            }
            return value;
        }

        static internal float ConvertFromVorbisFloat32(uint bits)
        {
            // do as much as possible with bit tricks in integer math
            var sign = ((int)bits >> 31);   // sign-extend to the full 32-bits
            var exponent = (int)((bits & 0x7fe00000) >> 21) - 788;  // grab the exponent, remove the bias
            var mantissa = (float)(((bits & 0x1fffff) ^ sign) + (sign & 1));  // grab the mantissa and apply the sign bit.  store as float

            // Clamp to +/-63 as libvorbis's _float32_unpack (sharedbook.c) does. The field reaches 2^235 and
            // 2^-788; unclamped, those overflow or underflow float, and a 0 mantissa at 2^128 gave 0 * Inf = NaN.
            // Clamped, every result is finite: |value| < 2^21 * 2^63.
            exponent = Math.Min(Math.Max(exponent, -63), 63);

            return mantissa * MathF.Pow(2f, exponent);
        }
    }
}
