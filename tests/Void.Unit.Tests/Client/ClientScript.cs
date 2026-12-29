using System;
using System.IO;

namespace Void.Unit.Tests.Client;

/// <summary>The scripts of the client image, which tests run from the repository.</summary>
internal static class ClientScript
{
    public static string Find(string name)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "src", "Client", name);

            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"src/Client/{name} was not found above the test output directory");
    }
}
