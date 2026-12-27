using System;
using System.Collections.Generic;
using System.Linq;

namespace OracleCorpus
{
    public struct Vec2Int
    {
        public int X;
        public int Y;
        public Vec2Int(int x, int y) { X = x; Y = y; }
        public int Dot(Vec2Int other) => X * other.X + Y * other.Y;
    }

    public interface IAdder<T>
    {
        T Combine(T a, T b);
    }

    public sealed class IntAdder : IAdder<int>
    {
        public int Combine(int a, int b) => a + b * 2;
    }

    /// <summary>
    /// Deterministic 15-case micro-corpus verifying semantic round-trip equivalence
    /// of mobwind's C# 9 --unity-compat export pipeline.
    /// </summary>
    public static class HardPatterns
    {
        private static readonly int[] LookupInts = { 3, 1, 4, 1, 5, 9, 2, 6, 5 };
        private static readonly float[] LookupFloats = { 0.5f, 1.25f, -2.5f, 3.0f };

        public static int ListAddClearAndSum()
        {
            var list = new List<int>();
            for (int i = 0; i < 12; i++)
                list.Add(i * 3);
            int first = list.Count;
            list.Clear();
            list.Add(7);
            list.Add(11);
            int sum = 0;
            foreach (int v in list)
                sum += v;
            return first * 100 + sum;
        }

        public static int DictionaryAndKeyValuePair()
        {
            var dict = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["Alpha"] = 10,
                ["Beta"] = 20,
                ["Gamma"] = 30,
            };
            int sum = dict["alpha"] + dict["BETA"];
            foreach (KeyValuePair<string, int> kv in dict)
                sum += kv.Key.Length * kv.Value;
            return sum;
        }

        public static int NullableHandling()
        {
            int? a = 42;
            int? b = null;
            int r1 = a.HasValue ? a.Value : -1;
            int r2 = b.GetValueOrDefault(99);
            return r1 * 10 + r2;
        }

        public static int TryCatchFinallyReturn()
        {
            int log = 0;
            int Helper(bool fail)
            {
                try
                {
                    log += 1;
                    if (fail) throw new InvalidOperationException("boom");
                    log += 10;
                    return 5;
                }
                catch (InvalidOperationException)
                {
                    log += 100;
                    return 9;
                }
                finally
                {
                    log += 1000;
                }
            }
            int x = Helper(false);
            int y = Helper(true);
            return log + x + y;
        }

        public static int StructValueCopy()
        {
            var v1 = new Vec2Int(3, 4);
            var v2 = v1;
            v2.X = 10;
            return v1.X * 100 + v1.Dot(v2);
        }

        public static int RefAndInParams()
        {
            void Bump(ref int target, in Vec2Int delta)
            {
                target += delta.X + delta.Y;
            }
            int val = 5;
            var d = new Vec2Int(7, 13);
            Bump(ref val, in d);
            Bump(ref val, in d);
            return val;
        }

        public static double MathConstants()
        {
            return Math.PI * 2.0 + Math.E;
        }

        public static int ValueTupleReturn()
        {
            (int min, int max) MinMax(int[] arr)
            {
                int lo = arr[0], hi = arr[0];
                for (int i = 1; i < arr.Length; i++)
                {
                    if (arr[i] < lo) lo = arr[i];
                    if (arr[i] > hi) hi = arr[i];
                }
                return (lo, hi);
            }
            var (mn, mx) = MinMax(LookupInts);
            return mx * 100 + mn;
        }

        public static int GenericInterfaceDispatch()
        {
            IAdder<int> adder = new IntAdder();
            int Run<T>(IAdder<T> a, T x, T y) => Convert.ToInt32(a.Combine(x, y));
            return Run(adder, 6, 7);
        }

        public static int StaticRvaIntArray()
        {
            int acc = 0;
            for (int i = 0; i < LookupInts.Length; i++)
                acc = acc * 3 + LookupInts[i];
            return acc;
        }

        public static float StaticRvaFloatArray()
        {
            float acc = 0f;
            for (int i = 0; i < LookupFloats.Length; i++)
                acc += LookupFloats[i] * (i + 1);
            return acc;
        }

        public static int SwitchJumpTable()
        {
            int total = 0;
            for (int k = 0; k < 10; k++)
            {
                switch (k)
                {
                    case 0: total += 1; break;
                    case 1: total += 3; break;
                    case 2: total += 7; break;
                    case 3: total += 13; break;
                    case 4: total += 21; break;
                    case 5: total += 31; break;
                    case 6: total += 43; break;
                    default: total += k; break;
                }
            }
            return total;
        }

        public static int ClosureAndDelegateCapture()
        {
            int factor = 3;
            Func<int, int> fn = x => x * factor + 1;
            int a = fn(4);
            factor = 5;
            int b = fn(4);
            return a * 100 + b;
        }

        public static int LinqEmptyAndAggregate()
        {
            int emptyCount = Enumerable.Empty<string>().Count();
            int sum = LookupInts.Where(x => x >= 3).Sum();
            return emptyCount * 100 + sum;
        }

        public static int NestedLoopsAndBreak()
        {
            int hits = 0;
            for (int i = 0; i < 8; i++)
            {
                for (int j = 0; j < 8; j++)
                {
                    if (i + j == 9) break;
                    if ((i * j) % 3 == 0) hits++;
                }
            }
            return hits;
        }
    }
}
