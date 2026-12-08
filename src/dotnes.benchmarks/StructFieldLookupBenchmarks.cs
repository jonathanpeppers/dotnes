using System.Globalization;
using BenchmarkDotNet.Attributes;

namespace dotnes.benchmarks;

[MemoryDiagnoser]
[InProcess] // BenchmarkDotNet 0.15.8 does not recognize .NET 11 in its out-of-process toolchain.
public class StructFieldLookupBenchmarks
{
    readonly Dictionary<string, List<(string Name, int Size)>> _layouts = new(StringComparer.Ordinal);
    string[] _fieldNames = [];

    [Params("1x5", "10x5", "50x16")]
    public string Layout { get; set; } = "";

    [Params(1, 32, 512)]
    public int LookupCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        string[] dimensions = Layout.Split('x');
        int structCount = int.Parse(dimensions[0], CultureInfo.InvariantCulture);
        int fieldCount = int.Parse(dimensions[1], CultureInfo.InvariantCulture);

        _layouts.Clear();
        for (int i = 0; i < structCount; i++)
        {
            var fields = new List<(string Name, int Size)>(fieldCount);
            for (int j = 0; j < fieldCount; j++)
                fields.Add((FieldName(i, j), 1 + (i + j) % 2));
            _layouts.Add($"Struct_{i}", fields);
        }

        string first = FieldName(0, 0);
        string middle = FieldName(structCount / 2, fieldCount / 2);
        string last = FieldName(structCount - 1, fieldCount - 1);
        _fieldNames = new string[LookupCount];
        for (int i = 0; i < _fieldNames.Length; i++)
        {
            _fieldNames[i] = (i % 4) switch
            {
                0 => first,
                1 => middle,
                2 => last,
                _ => "Missing",
            };
        }

        var sizes = Transpiler.BuildStructSizesByField(_layouts);
        foreach (string fieldName in _fieldNames)
        {
            sizes.TryGetValue(fieldName, out int indexed);
            int scanned = FindStructSizeByField(fieldName, _layouts);
            if (indexed != scanned)
                throw new InvalidOperationException($"Lookup for '{fieldName}' returned {indexed}, expected {scanned}.");
        }
    }

    [Benchmark(Baseline = true)]
    public int Scan()
    {
        int total = 0;
        foreach (string fieldName in _fieldNames)
            total += FindStructSizeByField(fieldName, _layouts);
        return total;
    }

    [Benchmark]
    public int Indexed()
    {
        var sizes = Transpiler.BuildStructSizesByField(_layouts);
        int total = 0;
        foreach (string fieldName in _fieldNames)
        {
            sizes.TryGetValue(fieldName, out int size);
            total += size;
        }
        return total;
    }

    static string FieldName(int structIndex, int fieldIndex) => $"Field_{structIndex}_{fieldIndex}";

    static int FindStructSizeByField(
        string fieldName,
        Dictionary<string, List<(string Name, int Size)>> structLayouts)
    {
        foreach (var kvp in structLayouts)
        {
            foreach (var field in kvp.Value)
            {
                if (field.Name == fieldName)
                {
                    int size = 0;
                    foreach (var f in kvp.Value)
                        size += f.Size;
                    return size;
                }
            }
        }
        return 0;
    }
}
