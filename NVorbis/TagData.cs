using NVorbis.Contracts;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NVorbis
{
    internal class TagData : ITagData
    {
        static readonly IReadOnlyList<string> s_emptyList = Array.Empty<string>();

        readonly Dictionary<string, IReadOnlyList<string>> _tags;

        public TagData(string vendor, string[] comments)
        {
            EncoderVendor = vendor;

            var tags = new Dictionary<string, IReadOnlyList<string>>();
            for (var i = 0; i < comments.Length; i++)
            {
                // Split on the FIRST '=' only; values may legitimately contain '=' (e.g. base64 padding).
                var parts = comments[i].Split(new[] { '=' }, 2);
                if (parts.Length == 1)
                {
                    parts = new[] { parts[0], string.Empty };
                }

                var bktIdx = parts[0].IndexOf('[');
                if (bktIdx > -1 && parts[0][parts[0].Length - 1] == ']')
                {
                    parts[1] = parts[0].Substring(bktIdx + 1, parts[0].Length - bktIdx - 2)
                                       .ToUpperInvariant()
                                     + ": "
                                     + parts[1];
                    parts[0] = parts[0].Substring(0, bktIdx);
                }

                if (tags.TryGetValue(parts[0].ToUpperInvariant(), out var list))
                {
                    ((List<string>)list).Add(parts[1]);
                }
                else
                {
                    tags.Add(parts[0].ToUpperInvariant(), new List<string> { parts[1] });
                }
            }
            _tags = tags;
        }

        public string GetTagSingle(string key, bool concatenate = false)
        {
            var values = GetTagMulti(key);
            if (values.Count > 0)
            {
                if (concatenate)
                {
                    // "\n", not Environment.NewLine: identical file bytes must give identical text on every
                    // platform (this string is stored, compared and hashed by callers), and \n is what the
                    // reference tool (vorbiscomment) writes between values (AUDIT finding 19).
                    return string.Join("\n", values.ToArray());
                }
                // Last wins for a repeated key. Vorbis allows repeats with no spec-defined precedence, so
                // this is a deliberate interpretation choice (first-wins would be equally valid), not a bug.
                return values[values.Count - 1];
            }
            return string.Empty;
        }

        public IReadOnlyList<string> GetTagMulti(string key)
        {
            if (_tags.TryGetValue(key.ToUpperInvariant(), out var values))
            {
                return values;
            }
            return s_emptyList;
        }

        public IReadOnlyDictionary<string, IReadOnlyList<string>> All => _tags;

        public string EncoderVendor { get; }

        public string Title => GetTagSingle("TITLE");

        public string Version => GetTagSingle("VERSION");

        public string Album => GetTagSingle("ALBUM");

        public string TrackNumber => GetTagSingle("TRACKNUMBER");

        public string Artist => GetTagSingle("ARTIST");

        public IReadOnlyList<string> Performers => GetTagMulti("PERFORMER");

        public string Copyright => GetTagSingle("COPYRIGHT");

        public string License => GetTagSingle("LICENSE");

        public string Organization => GetTagSingle("ORGANIZATION");

        public string Description => GetTagSingle("DESCRIPTION");

        public IReadOnlyList<string> Genres => GetTagMulti("GENRE");

        public IReadOnlyList<string> Dates => GetTagMulti("DATE");

        public IReadOnlyList<string> Locations => GetTagMulti("LOCATION");

        public string Contact => GetTagSingle("CONTACT");

        public string Isrc => GetTagSingle("ISRC");
    }
}