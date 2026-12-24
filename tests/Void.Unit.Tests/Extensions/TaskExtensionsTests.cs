using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Void.Proxy.Api.Extensions;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Extensions;

public class TaskExtensionsTests
{
    [Fact]
    public async Task LogsFailedAndCanceledTasks()
    {
        var messages = new List<string>();
        var logger = StandIn.Create<ILogger>((_, arguments) =>
        {
            messages.Add($"{arguments[0]} {arguments[2]}");
            return null;
        });

        var canceled = new CancellationToken(canceled: true);

        await Task.CompletedTask.CatchExceptions(logger, "Succeeded");
        await Task.FromException(new InvalidOperationException("example")).CatchExceptions(logger, "Failed");
        await Task.FromCanceled(canceled).CatchExceptions(logger, "Stopped");
        await StopAsync().CatchExceptions(logger, "Stopped itself");

        Assert.Collection(
            messages,
            message => Assert.StartsWith("Error Failed:\nSystem.InvalidOperationException: example", message),
            message =>
            {
                Assert.StartsWith("Error Stopped (Canceled)\nSystem.Threading.Tasks.TaskCanceledException", message);

                // Where CatchExceptions was called
                Assert.Contains(nameof(LogsFailedAndCanceledTasks), message);
            },
            message => Assert.StartsWith("Error Stopped itself (Canceled)\nSystem.OperationCanceledException", message));

        async Task StopAsync()
        {
            await Task.Yield();
            canceled.ThrowIfCancellationRequested();
        }
    }
}
