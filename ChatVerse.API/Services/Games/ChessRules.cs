using ChatVerse.API.Models.Games;

namespace ChatVerse.API.Services.Games;

// ============================================================
//  ChessRules — the end-of-game rules that can be judged from FEN
//  strings alone (no move generator needed):
//    • dead position / insufficient material   (FIDE 5.2.2)
//    • threefold repetition                    (FIDE 9.2)
//    • 50-move rule — halfmove clock           (FIDE 9.3)
//    • "can this side still checkmate?" for the timeout rule (FIDE 6.9)
//  Checkmate and stalemate need move generation; the client's chess.js
//  reports those (see ChessSession.SubmitMoveAsync).
// ============================================================

public static class ChessRules
{
    private readonly record struct Piece(char Type, bool White, bool LightSquare);

    private static List<Piece> Pieces(string fen)
    {
        var list = new List<Piece>();
        var board = fen.Split(' ')[0];
        var rank = 7;
        var file = 0;
        foreach (var ch in board)
        {
            if (ch == '/') { rank--; file = 0; continue; }
            if (char.IsDigit(ch)) { file += ch - '0'; continue; }
            list.Add(new Piece(char.ToLowerInvariant(ch), char.IsUpper(ch), (file + rank) % 2 == 1));
            file++;
        }
        return list;
    }

    /// <summary>Neither side can ever checkmate: bare kings, a single minor
    /// piece in total, or only bishops that all stand on one square colour.</summary>
    public static bool IsDeadPosition(string fen)
    {
        try
        {
            var others = Pieces(fen).Where(p => p.Type != 'k').ToList();
            if (others.Any(p => p.Type is 'p' or 'r' or 'q')) return false;
            if (others.Count <= 1) return true;
            return others.All(p => p.Type == 'b')
                && others.Select(p => p.LightSquare).Distinct().Count() == 1;
        }
        catch { return false; }
    }

    /// <summary>Could <paramref name="side"/> still checkmate at all? A bare
    /// king, or king + one bishop/knight, can't — so running out of time
    /// against it is a draw rather than a loss.</summary>
    public static bool CanMate(string fen, ChessColor side)
    {
        try
        {
            var mine = Pieces(fen).Where(p => p.White == (side == ChessColor.White) && p.Type != 'k').ToList();
            if (mine.Any(p => p.Type is 'p' or 'r' or 'q')) return true;
            return mine.Count >= 2;
        }
        catch { return true; }
    }

    /// <summary>Halfmove clock (moves since the last capture or pawn move).</summary>
    public static int HalfmoveClock(string fen)
    {
        var parts = fen.Split(' ');
        return parts.Length >= 5 && int.TryParse(parts[4], out var n) ? n : 0;
    }

    /// <summary>The same position — pieces, side to move, castling rights,
    /// en-passant square — has now appeared three times.</summary>
    public static bool IsThreefold(string startFen, IEnumerable<string> fensAfterEachMove)
    {
        static string Key(string fen) => string.Join(' ', fen.Split(' ').Take(4));
        var all = new List<string> { startFen };
        all.AddRange(fensAfterEachMove);
        if (all.Count < 5) return false;
        var last = Key(all[^1]);
        return all.Count(f => Key(f) == last) >= 3;
    }
}
