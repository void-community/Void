using Xunit.Sdk;
using Xunit.v3;

// A process that one test starts briefly holds open the script another test is writing, and Linux refuses to run a script that is open for writing.
[assembly: Parallelization(Mode = ParallelMode.None)]
