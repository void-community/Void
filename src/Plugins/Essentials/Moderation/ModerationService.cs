using Nito.Disposables.Internals;
using Void.Minecraft.Commands.Brigadier;
using Void.Minecraft.Commands.Brigadier.Context;
using Void.Minecraft.Commands.Brigadier.Extensions;
using Void.Minecraft.Commands.Brigadier.Suggestion;
using Void.Minecraft.Players.Extensions;
using Void.Proxy.Api.Commands;
using Void.Proxy.Api.Events;
using Void.Proxy.Api.Events.Plugins;
using Void.Proxy.Api.Players;
using Void.Proxy.Plugins.Common.Services;

namespace Void.Proxy.Plugins.Essentials.Moderation;

public class ModerationService(IPlayerService players, ICommandService commands, Plugin plugin) : IPluginCommonService
{
    [Subscribe]
    public void OnPluginLoading(PluginLoadingEvent @event)
    {
        if (@event.Plugin != plugin)
            return;

        commands.Register(builder => builder
            .Literal("kick")
            .Then(builder => builder
                .Argument("name", Arguments.String())
                .Suggests(SuggestPlayer)
                .Executes(KickAsync)
                .Then(builder => builder
                    .Argument("reason", Arguments.GreedyString())
                    .Executes(KickAsync))));
    }

    private async ValueTask<int> KickAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var name = context.GetArgument<string>("name");
        var reason = context.TryGetArgument<string>("reason", out var textReason) ? textReason : "You have been kicked by an operator.";

        if (string.IsNullOrWhiteSpace(name))
            return 1;

        if (!players.TryGetByName(name, out var target))
            return 1;

        await target.KickAsync(reason, cancellationToken);
        return 0;
    }

    private Suggestions SuggestPlayer(CommandContext context, SuggestionsBuilder builder)
    {
        return players.All
            .Where(player => player.IsMinecraft)
            .Select(player => player.Profile)
            .WhereNotNull()
            .Select(profile => profile.Username)
            .Aggregate(builder, (suggestionsBuilder, name) => suggestionsBuilder.Suggest(name))
            .Build();
    }
}
