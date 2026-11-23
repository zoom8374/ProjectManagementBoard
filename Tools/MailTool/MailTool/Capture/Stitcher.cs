namespace MailTool.Capture
{
    /// <summary>
    /// Joins screenshots of the same screen area taken while its content scrolls down into one tall image.
    /// For each new frame: rows that stayed in place at the top/bottom (a fixed header, toolbar or footer of the web mail) are
    /// set aside, the scroll distance is found by matching row fingerprints of the moving middle band, and only the newly
    /// revealed rows are appended. The fixed header appears once at the top and the last frame's footer once at the bottom.
    /// </summary>
    internal sealed class Stitcher
    {
        public enum Result { Added, NoChange, NotFound, Full }

        public const int MaxHeight = 30000;
        private const double MinScore = 0.85;
        private const double MaxFixedShare = 0.4;

        private readonly int _w, _h;
        private readonly List<int[]> _rows = new();      // the image so far, row by row (without the last frame's footer)
        private PixelFrame _last;
        private ulong[] _lastHash;
        private int _endInLast;                          // rows [0, _endInLast) of _last are already in _rows
        private bool _started;

        public Stitcher(PixelFrame first)
        {
            _w = first.Width;
            _h = first.Height;
            _last = first;
            _lastHash = RowHashes(first);
        }

        public int Frames { get; private set; } = 1;
        public int Height => _started ? _rows.Count + (_h - _endInLast) : _h;

        /// <summary>Scroll distance (pixels) found for the last added frame.</summary>
        public int LastShift { get; private set; }

        /// <summary>Height of the moving (non-fixed) band of the last comparison.</summary>
        public int LastBand { get; private set; }

        public Result Add(PixelFrame next)
        {
            if (next.Width != _w || next.Height != _h) return Result.NotFound;
            var hb = RowHashes(next);
            var ha = _lastHash;

            if (ha.AsSpan().SequenceEqual(hb)) return Result.NoChange;
            if (Height >= MaxHeight) return Result.Full;

            // Fixed rows: identical at the same place in both frames (from the top and from the bottom).
            int cap = (int)(_h * MaxFixedShare);
            int top = 0;
            while (top < cap && ha[top] == hb[top]) top++;
            int bottom = 0;
            while (bottom < cap && ha[_h - 1 - bottom] == hb[_h - 1 - bottom]) bottom++;
            int band = _h - top - bottom;
            LastBand = band;
            int minOverlap = Math.Max(16, band / 20);
            if (band < minOverlap + 1) return Result.NotFound;

            // Rows that carry information: ignore the most common row (blank background) when scoring.
            var common = MostCommon(hb, top, _h - bottom);

            int bestDy = -1, bestMatches = 0;
            double bestScore = 0;
            for (int dy = 1; dy <= band - minOverlap; dy++)
            {
                int total = 0, matches = 0;
                int end = _h - bottom - dy;
                for (int y = top; y < end; y++)
                {
                    ulong v = hb[y];
                    if (v == common) continue;
                    total++;
                    if (v == ha[y + dy]) matches++;
                }
                if (total < 8) continue;
                double score = (double)matches / total;
                bool better = score > bestScore + 1e-9
                              || (Math.Abs(score - bestScore) <= 1e-9 && matches > bestMatches)
                              || (Math.Abs(score - bestScore) <= 1e-9 && matches == bestMatches && LastShift > 0
                                  && Math.Abs(dy - LastShift) < Math.Abs(bestDy - LastShift));
                if (better) { bestScore = score; bestDy = dy; bestMatches = matches; }
            }
            if (bestDy < 0 || bestScore < MinScore) return Result.NotFound;

            if (!_started)
            {   // first join: everything of the first frame above its footer
                for (int y = 0; y < _h - bottom; y++) _rows.Add(Row(_last, y));
                _endInLast = _h - bottom;
                _started = true;
            }

            // _endInLast (a row of the previous frame) is row _endInLast - dy of the new one.
            int from = Math.Max(top, _endInLast - bestDy);
            int to = _h - bottom;
            for (int y = from; y < to && _rows.Count < MaxHeight; y++) _rows.Add(Row(next, y));
            _endInLast = to;

            _last = next;
            _lastHash = hb;
            LastShift = bestDy;
            Frames++;
            return Result.Added;
        }

        /// <summary>The joined image (the last frame's footer at the bottom).</summary>
        public PixelFrame Build()
        {
            if (!_started) return _last;
            int h = _rows.Count + (_h - _endInLast);
            var px = new int[_w * h];
            int y = 0;
            foreach (var row in _rows) Array.Copy(row, 0, px, (y++) * _w, _w);
            for (int r = _endInLast; r < _h; r++) Array.Copy(_last.Px, r * _w, px, (y++) * _w, _w);
            return new PixelFrame(_w, h, px);
        }

        private int[] Row(PixelFrame f, int y)
        {
            var row = new int[_w];
            Array.Copy(f.Px, y * _w, row, 0, _w);
            return row;
        }

        /// <summary>Fingerprint per row (FNV-1a), leaving out a strip on the right where a moving scrollbar may sit.</summary>
        private static ulong[] RowHashes(PixelFrame f)
        {
            int x0 = Math.Min(2, f.Width / 4);
            int x1 = f.Width - Math.Min(24, f.Width / 8);
            var hashes = new ulong[f.Height];
            for (int y = 0; y < f.Height; y++)
            {
                ulong h = 14695981039346656037UL;
                int i = y * f.Width;
                for (int x = x0; x < x1; x++)
                {
                    h ^= (uint)(f.Px[i + x] & 0xFFFFFF);
                    h *= 1099511628211UL;
                }
                hashes[y] = h;
            }
            return hashes;
        }

        private static ulong MostCommon(ulong[] h, int from, int to)
        {
            var counts = new Dictionary<ulong, int>();
            ulong best = 0;
            int bestN = 0;
            for (int y = from; y < to; y++)
            {
                counts.TryGetValue(h[y], out int n);
                counts[h[y]] = ++n;
                if (n > bestN) { bestN = n; best = h[y]; }
            }
            // Only treat it as "background" when it really repeats.
            return bestN >= 3 ? best : 0;
        }
    }
}
