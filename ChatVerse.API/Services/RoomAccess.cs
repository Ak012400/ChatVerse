using ChatVerse.Domain.Entities;
using ChatVerse.Infrastructure.Persistence.MongoDB;
using ChatVerse.Infrastructure.Persistence.Redis;

namespace ChatVerse.API.Services;

/// <summary>
/// Who may enter a chat room.
///
///  • Seeded public rooms (no creator)      → anyone ("open").
///  • User-created rooms (public or private) → only the creator and people
///    the creator APPROVED. Everyone else must request entry; the creator
///    approves or declines.
///
/// Status values: open | owner | approved | pending | declined | none.
/// </summary>
public static class RoomAccess
{
    public static bool CanEnter(string status) => status is "open" or "owner" or "approved";

    public static async Task<string> GetStatusAsync(
        MongoService mongo, RedisService redis, Room room, string userId, string username)
    {
        if (string.IsNullOrEmpty(room.CreatedBy)) return "open";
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
