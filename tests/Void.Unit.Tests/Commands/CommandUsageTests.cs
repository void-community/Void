using System.Linq;
using System.Threading.Tasks;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.ArgumentTypes;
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

    [Fact]
    public async Task UsageCountsChildrenOfTheSameTextOnce()
    {
        var source = StandIn.Create<ICommandSource>((_, _) => null);
        var dispatcher = new CommandDispatcher();

        // The first command needs one of its two children, the second also runs without one.
        var set = LiteralArgumentBuilder.Create("set").Build();
        var toggle = LiteralArgumentBuilder.Create("toggle").Executes(_ => 0).Build();

        foreach (var command in new[] { set, toggle })
        {
            // A literal that is named like the usage of an argument, next to that argument
            command.AddChild(LiteralArgumentBuilder.Create("<flag>").Executes(_ => 0).Build());
            command.AddChild(RequiredArgumentBuilder.Create("flag", BoolArgumentType.Bool()).Executes(_ => 0).Build());
            dispatcher.Root.AddChild(command);
        }

        // Texts that differ only in case are not the same
        var cases = LiteralArgumentBuilder.Create("cases").Build();
        cases.AddChild(LiteralArgumentBuilder.Create("x").Executes(_ => 0).Build());
        cases.AddChild(LiteralArgumentBuilder.Create("X").Executes(_ => 0).Build());
        dispatcher.Root.AddChild(cases);

        var smartUsage = await dispatcher.GetSmartUsageAsync(dispatcher.Root, source, TestContext.Current.CancellationToken);

        Assert.Equal("set <flag>", smartUsage[set]);

        // Mojang's Brigadier writes the brackets twice here: around each child that may be left out, and around the one text that is left of them
        Assert.Equal("toggle [[<flag>]]", smartUsage[toggle]);
        Assert.Equal("cases (x|X)", smartUsage[cases]);
    }
}
