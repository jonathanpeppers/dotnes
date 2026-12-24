using dotnes;

const string Usage = "Usage: dotnes.exe mydll.dll chr_generic.s";

var logger = new ConsoleLogger();

if (args.Contains("--help"))
{
    Console.WriteLine(Usage);
    return 0;
}

if (args.Length < 2
    || string.IsNullOrWhiteSpace(args[0])
    || string.IsNullOrWhiteSpace(args[1]))
{
    Console.Error.WriteLine(Usage);
    return 1;
}

string targetPath = args[0];
string assemblyFile = args[1];

if (!File.Exists(targetPath))
{
    logger.WriteError($"The target path '{targetPath}' does not exist.");
    return 1;
}

if (!File.Exists(assemblyFile))
{
    logger.WriteError($"The assembly file '{assemblyFile}' does not exist.");
    return 1;
}

string outputPath = Path.ChangeExtension(targetPath, "nes");

logger.WriteStatus("Running compiler.");
logger.WriteStatus($"Target Path: {targetPath}");
logger.WriteStatus($"Assembly File: {assemblyFile}");
logger.WriteStatus($"Output Path: {outputPath}");

using var input = File.OpenRead(targetPath);
using var output = File.Create(outputPath);
using var transpiler = new Transpiler(input, [ new AssemblyReader (assemblyFile) ], logger);
transpiler.Write(output);
return 0;
