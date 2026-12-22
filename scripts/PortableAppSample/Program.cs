var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "payload.txt")).Trim();
if (text != "sample-content") return 1;
Console.WriteLine("WinSpace portable sample: " + text);
return 0;
