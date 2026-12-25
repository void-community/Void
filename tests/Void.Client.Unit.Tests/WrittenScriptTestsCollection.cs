using Xunit;

namespace Void.Client.Unit.Tests;

// A process that another test starts briefly holds open the script a test is writing, and Linux refuses to run a script that is open for writing.
[CollectionDefinition(DisableParallelization = true)]
public class WrittenScriptTestsCollection;
