using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.Redis;

namespace ChatVerse.API.Services;

/// <summary>
/// Who may enter a chat room.
///
///  • The site's own public rooms (#general, Gaming Lounge, Mini Game,
///    Music…) → anyone ("open").
///  • Rooms a USER created → only the creator and people the creator
///    APPROVED. Everyone else must request entry; the creator approves or
///    declines.
///
/// Status values: open | owner | approved | pending | declined | none.
/// </summary>
public static class RoomAccess
{
    public static bool CanEnter(string status) => status is "open" or "owner" or "approved";

    /// <summary>
    /// True only for rooms made through POST /api/rooms: those always get the
    /// creator's user id, IsPrivate = true and an invite token. The site's
    /// seeded rooms are listed publicly and have no invite token.
    ///
    /// The first version keyed this on "CreatedBy is empty" alone. The live
    /// database's seeded rooms DO carry a CreatedBy value, so every public
    /// room (general, gaming lounge, mini game, music…) got locked behind
    /// owner approval.
    /// </summary>
    public static bool IsUserCreated(Room room) =>
        Guid.TryParse(room.CreatedBy, out _)
        && (room.IsPrivate || !string.IsNullOrEmpty(room.InviteToken));

    public static async Task<string> GetStatusAsync(
        MongoService mongo, RedisService redis, Room room, string userId, string username)
    {
        if (!IsUserCreated(room)) return "open";
        if (room.CreatedBy == userId) return "owner";

        var member = await mongo.GetRoomMemberAsync(room.Slug, userId);
        if (member is not null) return member.Status;

        // People who joined through an invite link BEFORE approvals existed
        // are in the Redis joined-rooms set — keep them in (one-time move
        // into the membership collection).
        var joined = await redis.GetJoinedRoomsAsync(userId);
        if (joined.Contains(room.Slug))
        {
            await mongo.UpsertApprovedRoomMemberAsync(room.Slug, userId, username, decidedBy: null);
            return "approved";
        }
        return "none";
    }
}
