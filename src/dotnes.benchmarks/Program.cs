using BenchmarkDotNet.Running;
using dotnes.benchmarks;

BenchmarkSwitcher.FromAssembly(typeof(StructFieldLookupBenchmarks).Assembly).Run(args);
