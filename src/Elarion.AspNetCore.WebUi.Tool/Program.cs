using Elarion.AspNetCore.WebUi.Tool;

if (args is not [var directory, var output]) {
    Console.Error.WriteLine("usage: dotnet-elarion-webui <folder of the built web UI> <pack to write>");
    return 1;
}

Console.WriteLine($"ElarionWebUi: {WebUiPacker.Pack(directory, output)}");
return 0;
