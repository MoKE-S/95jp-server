using System.Globalization;
using DfoServer.Game.Accounts;
using DfoServer.Game.Characters;
using DfoServer.Game.Inventory.Models;
using DfoServer.Game.Inventory.Services;
using DfoServer.Game.Session;

namespace DfoServer.Development;

internal static partial class DevelopmentGm
{
    static readonly string[] CapacityOperations = ["vault", "account-cargo", "bag", "avatar", "gold-limit", "auction-limit"];

    static string ExecuteCapacity(ICharacterRepository repository, AccountOwners owners, GameSession? live, DevelopmentRequest request)
    {
        if (request.Args.Length is not (1 or 2) ||
            !ushort.TryParse(request.Args[0], NumberStyles.None, CultureInfo.InvariantCulture, out ushort id) || id == 0)
            throw new InvalidDataException("用法：capacity <角色名> <角色ID> [vault|account-cargo|bag|avatar|gold-limit|auction-limit]");
        bool write = request.Args.Length == 2;
        string operation = write ? request.Args[1] : "";
        if (write && !CapacityOperations.Contains(operation, StringComparer.Ordinal))
            throw new InvalidDataException("不认识的扩容项");
        Character CheckIdentity(Character current) => current.Id == id ? current :
            throw new InvalidOperationException("角色身份已变化，请刷新后重试");
        if (!write)
            return Target(live, owners, repository, request, false, (_, current) => DescribeCapacity(CheckIdentity(current)));

        Character after;
        if (operation == "account-cargo")
        {
            // 共享账号仓库容量改变时，其他已选角色也会持有旧快照，整个账号须处于选角。
            Character Apply(AccountOwners.Lease owner, Character current) =>
                InventoryService.Commit(repository, owner, current, CapacityPlan(CheckIdentity(current), operation));
            after = live is not null
                ? live.WithUnselectedDevelopmentOwner(request.Name, Apply, "账号有已选角色，请先整个账号回到选角再修改账号金库容量")
                : WithLease(owners, request.Account, owner => Apply(owner, LoadByName(repository, owner, request.Name)));
        }
        else
        {
            after = Commit(live, owners, repository, request, true,
                current => CapacityPlan(CheckIdentity(current), operation), "扩容设置被拒绝");
        }
        return DescribeCapacity(after);
    }

    internal static InventoryResult CapacityPlan(Character character, string operation)
    {
        var before = character.Inventory;
        var after = operation switch
        {
            "vault" => before with { CargoCapacity = 264 },
            "account-cargo" => before with { AccountCargo = before.AccountCargo with { Capacity = 240 } },
            "bag" => before with { Expansion = 24 },
            "avatar" => before with { AvatarExpansion = 315 },
            "gold-limit" => before with { GoldCarryLimit = int.MaxValue },
            "auction-limit" => before with { AuctionGoldLimit = int.MaxValue },
            _ => throw new InvalidDataException("不认识的扩容项")
        };
        return new(true, 0, new InventoryPlan(before, after, "gm_capacity", new(character)));
    }

    static string DescribeCapacity(Character character)
    {
        var inventory = character.Inventory;
        return Ok(new { id = character.Id, name = character.Name, rev = character.Revision,
            limits = new { vault = inventory.CargoCapacity, vaultMaximum = 264,
                accountCargo = inventory.AccountCargo.Capacity, accountCargoMaximum = 240,
                bag = inventory.Expansion, bagMaximum = 24, avatar = inventory.AvatarExpansion, avatarMaximum = 315,
                goldLimit = inventory.GoldCarryLimit, auctionLimit = inventory.AuctionGoldLimit, goldLimitMaximum = int.MaxValue } });
    }
}
