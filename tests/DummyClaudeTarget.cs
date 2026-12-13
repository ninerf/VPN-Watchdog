using System;
using System.Threading;

class DummyClaudeTarget
{
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--sleep")
        {
            Thread.Sleep(60000);
        }
        return 0;
    }
}
