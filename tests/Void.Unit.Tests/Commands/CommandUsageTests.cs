using System.Linq;
using System.Threading.Tasks;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.Builder;
using Void.Proxy.Api.Commands;
using Xunit;
using static Void.Unit.Tests.Players.PlayerServiceDisconnectTests;

namespace Void.Unit.Tests.Commands;

public class CommandUsageTests
{
    [Fact]
    public async Task UsageShowsWhereARedirectLeads()
    {
        var source = StandIn.Create<ICommandSource>((_, _) => null);
        var dispatcher = new CommandDispatcher();
        var paint = LiteralArgumentBuilder.Create("paint").Executes(_ => 0).Build();
        var dye = LiteralArgumentBuilder.Create("dye").Redirect(paint).Build();
        dispatcher.Root.AddChild(paint);
        dispatcher.Root.AddChild(dye);
        dispatcher.Root.AddChild(LiteralArgumentBuilder.Create("all").Redirect(dispatcher.Root).Build());

        Assert.Equal(["paint", "dye -> paint", "all ..."], await dispatcher.GetAllUsageAsync(dispatcher.Root, source, restricted: false, TestContext.Current.CancellationToken));
        Assert.Equal(["dye -> paint"], await dispatcher.GetAllUsageAsync(dye, source, restricted: false, TestContext.Current.CancellationToken));

        var smartUsage = await dispatcher.GetSmartUsageAsync(dispatcher.Root, source, TestContext.Current.CancellationToken);
        Assert.Equal(["paint", "dye -> paint", "all ..."], dispatcher.Root.Children.Select(child => smartUsage[child]));
    }

    [Fact]
    public async Task UsageShowsARedirectBelowACommandThatRuns()
    {
        var source = StandIn.Create<ICommandSource>((_, _) => null);
        var dispatcher = new CommandDispatcher();
        var paint = LiteralArgumentBuilder.Create("paint").Executes(_ => 0).Build();
        var again = LiteralArgumentBuilder.Create("again").Redirect(paint).Build();
        paint.AddChild(again);
        dispatcher.Root.AddChild(paint);

        Assert.Equal(["paint", "paint again -> paint"], await dispatcher.GetAllUsageAsync(dispatcher.Root, source, restricted: false, TestContext.Current.CancellationToken));
        Assert.Equal("paint [again]", (await dispatcher.GetSmartUsageAsync(dispatcher.Root, source, TestContext.Current.CancellationToken))[paint]);
        Assert.Equal("[again] -> paint", (await dispatcher.GetSmartUsageAsync(paint, source, TestContext.Current.CancellationToken))[again]);
    }

    [Fact]
    public async Task UsageShowsAChoiceBetweenItsBrackets()
    {
        var source = StandIn.Create<ICommandSource>((_, _) => null);
        var dispatcher = new CommandDispatcher();

        // The first command needs one of its two children, the second also runs without one.
        var mix = LiteralArgumentBuilder.Create("mix").Build();
        var optional = LiteralArgumentBuilder.Create("optional").Executes(_ => 0).Build();

        foreach (var command in new[] { mix, optional })
        {
            command.AddChild(LiteralArgumentBuilder.Create("x").Executes(_ => 0).Build());
            command.AddChild(LiteralArgumentBuilder.Create("y").Executes(_ => 0).Build());
            dispatcher.Root.AddChild(command);
        }

        var smartUsage = await dispatcher.GetSmartUsageAsync(dispatcher.Root, source, TestContext.Current.CancellationToken);

        Assert.Equal("mix (x|y)", smartUsage[mix]);
        Assert.Equal("optional [x|y]", smartUsage[optional]);
    }
}
