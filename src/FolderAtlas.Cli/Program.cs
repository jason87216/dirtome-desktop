using System.Text;
using FolderAtlas.Cli;

try
{
    Console.OutputEncoding = Encoding.UTF8;
    Console.InputEncoding = Encoding.UTF8;
}
catch (IOException)
{
    // Some agent hosts start us without any console; talk UTF-8 to the pipes directly.
    var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
    Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
    Console.SetIn(new StreamReader(Console.OpenStandardInput(), utf8));
}
return await new CliRunner(Console.Out, Console.Error, Console.In).RunAsync(args);
