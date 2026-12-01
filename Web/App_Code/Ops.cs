using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;

namespace PoultryERP
{
    /// <summary>Birds of one flock in a shed on a given day, before that day's mortality/culls/sales.</summary>
    public class ShedPosition
    {
        public int ShedId, FlockId, Opening, InQty, OutQty;
        public int Available { get { return Opening + InQty - OutQty; } }
    }

    /// <summary>Business rules shared by Daily Entry, Flocks, Transfers and Medication screens.</summary>
    public static class Ops
    {
        const string PositionSql = @"
SELECT FlockId,
       SUM(CASE WHEN MoveDate < @d THEN Qty ELSE 0 END) AS Opening,
       SUM(CASE WHEN MoveDate = @d AND Kind IN (N'PLACE', N'TIN') THEN Qty ELSE 0 END) AS InQty,
       SUM(CASE WHEN MoveDate = @d AND Kind = N'TOUT' THEN -Qty ELSE 0 END) AS OutQty
FROM dbo.vBirdMovement
WHERE ShedId = @s AND MoveDate <= @d
GROUP BY FlockId
HAVING SUM(CASE WHEN MoveDate < @d THEN Qty ELSE 0 END) <> 0
    OR SUM(CASE WHEN MoveDate = @d AND Kind IN (N'PLACE', N'TIN', N'TOUT') THEN 1 ELSE 0 END) > 0";

        public static List<ShedPosition> Positions(SqlConnection c, SqlTransaction t, int shedId, DateTime d)
        {
            var dt = c == null ? Db.Query(PositionSql, Db.P("@s", shedId), Db.P("@d", d)) : Db.Query(c, t, PositionSql, Db.P("@s", shedId), Db.P("@d", d));
            var list = new List<ShedPosition>();
            foreach (DataRow r in dt.Rows)
                list.Add(new ShedPosition { ShedId = shedId, FlockId = Db.Int(r["FlockId"]), Opening = Db.Int(r["Opening"]), InQty = Db.Int(r["InQty"]), OutQty = Db.Int(r["OutQty"]) });
            return list;
        }

        /// <summary>The flock that occupies the shed on the date (largest available count), or null.</summary>
        public static ShedPosition Occupant(int shedId, DateTime d) { return Occupant(null, null, shedId, d); }

        public static ShedPosition Occupant(SqlConnection c, SqlTransaction t, int shedId, DateTime d)
        {
            ShedPosition best = null;
            foreach (var p in Positions(c, t, shedId, d))
                if (p.Available > 0 && (best == null || p.Available > best.Available)) best = p;
            return best;
        }

        /// <summary>
        /// After any change to movements, the running balance of a shed+flock must never go negative on
        /// a later date (e.g. raising mortality after birds were already shifted out). Returns the first bad date.
        /// </summary>
        public static DateTime? FirstNegativeBalance(SqlConnection c, SqlTransaction t, int shedId, int flockId)
        {
            const string sql = @"
SELECT TOP (1) MoveDate FROM (
    SELECT MoveDate, SUM(Q) OVER (ORDER BY MoveDate ROWS UNBOUNDED PRECEDING) AS Bal
    FROM (SELECT MoveDate, SUM(Qty) AS Q FROM dbo.vBirdMovement WHERE ShedId = @s AND FlockId = @f GROUP BY MoveDate) x
) y WHERE Bal < 0 ORDER BY MoveDate";
            return Db.NDate(Db.Scalar(c, t, sql, Db.P("@s", shedId), Db.P("@f", flockId)));
        }

        public static void EnsureNoNegative(SqlConnection c, SqlTransaction t, int shedId, int flockId)
        {
            var bad = FirstNegativeBalance(c, t, shedId, flockId);
            if (bad.HasValue)
                throw new InvalidOperationException("This change would make the bird count of shed " + ShedCode(c, t, shedId) +
                    " negative on " + bad.Value.ToString("dd-MM-yyyy") + ". Check later transfers / entries first.");
        }

        public static string ShedCode(SqlConnection c, SqlTransaction t, int shedId)
        {
            return Db.Str(c == null ? Db.Scalar("SELECT Code FROM dbo.Shed WHERE ShedId = @s", Db.P("@s", shedId))
                                    : Db.Scalar(c, t, "SELECT Code FROM dbo.Shed WHERE ShedId = @s", Db.P("@s", shedId)));
        }

        /// <summary>
        /// Edit-lock rule for daily records. Managers may edit any past date (audited).
        /// Supervisors: only their sheds, only within the company edit window, unless a manager override exists.
        /// </summary>
        public static bool CanEditDay(int shedId, DateTime d, out string reason)
        {
            reason = null;
            if (d.Date > DateTime.Today) { reason = "Future dates cannot be entered."; return false; }
            if (Ctx.IsManager) return true;
            if (Ctx.Role != Roles.Supervisor) { reason = "Your role can view but not enter daily records."; return false; }
            if (!Ctx.CanAccessShed(shedId)) { reason = "This shed is not assigned to you."; return false; }
            var window = Ctx.Company.EditWindowDays;
            if (d.Date >= DateTime.Today.AddDays(-window)) return true;
            int n = Db.Int(Db.Scalar(@"SELECT COUNT(*) FROM dbo.EditOverride WHERE CompanyId = @c AND IsRevoked = 0 AND ExpiresOn > SYSDATETIME()
                                       AND (ShedId IS NULL OR ShedId = @s) AND @d BETWEEN FromDate AND ToDate AND (GrantedToUserId IS NULL OR GrantedToUserId = @u)",
                Db.P("@c", Ctx.CompanyId), Db.P("@s", shedId), Db.P("@d", d), Db.P("@u", Ctx.UserId)));
            if (n > 0) return true;
            reason = "Records older than " + (window == 0 ? "today" : window + " day(s)") + " are locked. Ask your manager for an edit override.";
            return false;
        }

        public static DataRow Shed(int shedId)
        {
            return Db.Row("SELECT * FROM dbo.vShedInfo WHERE ShedId = @s AND CompanyId = @c", Db.P("@s", shedId), Db.P("@c", Ctx.CompanyId));
        }

        public static DataRow Flock(int flockId)
        {
            return Db.Row("SELECT f.*, b.Name AS BreedName FROM dbo.Flock f JOIN dbo.Breed b ON b.BreedId = f.BreedId WHERE f.FlockId = @f AND f.CompanyId = @c",
                Db.P("@f", flockId), Db.P("@c", Ctx.CompanyId));
        }

        public static Reports.StdRow Standard(int breedId, int ageDays)
        {
            var dt = Db.Query(@"SELECT * FROM dbo.BreedStandard WHERE BreedId = @b AND AgeWeek IN
                                (SELECT MAX(AgeWeek) FROM dbo.BreedStandard WHERE BreedId = @b AND AgeWeek <= @w
                                 UNION SELECT MIN(AgeWeek) FROM dbo.BreedStandard WHERE BreedId = @b AND AgeWeek > @w) ORDER BY AgeWeek",
                                Db.P("@b", breedId), Db.P("@w", ageDays / 7));
            if (dt.Rows.Count == 0) return null;
            var wk = Reports.StdRow.From(dt.Rows[0]);
            if (wk.AgeWeek > ageDays / 7) return null;
            return Reports.StdRow.Interpolate(wk, dt.Rows.Count > 1 ? Reports.StdRow.From(dt.Rows[1]) : null, ageDays);
        }

        public static bool IsBroiler(DataRow flock)
        {
            return flock != null && flock.Table.Columns.Contains("FlockType") && Db.Str(flock["FlockType"]) == "Broiler";
        }

        /// <summary>Birds of a flock in a shed that can still leave on a date: available, less that day's
        /// mortality / culls / sold entries and other broiler liftings (optionally excluding one sale).</summary>
        public static int Movable(SqlConnection c, SqlTransaction t, int shedId, int flockId, DateTime d, int? excludeSaleId)
        {
            int avail = 0;
            foreach (var p in Positions(c, t, shedId, d)) if (p.FlockId == flockId) avail = p.Available;
            int used = Db.Int(Db.Scalar(c, t, "SELECT ISNULL(SUM(Mortality + Culls + BirdsSold),0) FROM dbo.DailyLog WHERE ShedId = @s AND FlockId = @f AND LogDate = @d",
                Db.P("@s", shedId), Db.P("@f", flockId), Db.P("@d", d)));
            int lifted = Db.Int(Db.Scalar(c, t, @"SELECT ISNULL(SUM(CAST(Qty AS INT)),0) FROM dbo.Sale WHERE ShedId = @s AND FlockId = @f AND SaleDate = @d
                                                 AND Product = N'Broiler Bird' AND (@x IS NULL OR SaleId <> @x)",
                Db.P("@s", shedId), Db.P("@f", flockId), Db.P("@d", d), Db.P("@x", excludeSaleId)));
            return Math.Max(0, avail - used - lifted);
        }

        /// <summary>A destination shed may receive birds only if it is empty or holds the same flock, and is not being cleaned.</summary>
        public static string CheckDestination(SqlConnection c, SqlTransaction t, int shedId, int flockId, DateTime d)
        {
            var st = Db.Str(Db.Scalar(c, t, "SELECT Status FROM dbo.Shed WHERE ShedId = @s", Db.P("@s", shedId)));
            if (st == "Cleaning") return "Destination shed is marked Cleaning. Change its status to Active or Vacant first.";
            if (st == "Quarantine") return "Destination shed is under Quarantine.";
            foreach (var p in Positions(c, t, shedId, d))
                if (p.FlockId != flockId && p.Available > 0)
                    return "Destination shed already holds another flock (" + Db.Str(Db.Scalar(c, t, "SELECT FlockCode FROM dbo.Flock WHERE FlockId = @f", Db.P("@f", p.FlockId))) +
                           "). Flocks of different age cannot be mixed.";
            return null;
        }

        /// <summary>
        /// Destination check for a flock transfer, allowing lot mixing: the shed may hold one other flock of the same
        /// bird type whose hatch date is within Company.LotMixMaxDays of this flock. Then <paramref name="mixInto"/> is that
        /// flock: the received birds join it. Returns an error message, or null when the transfer is allowed.
        /// </summary>
        public static string CheckTransferDestination(SqlConnection c, SqlTransaction t, int shedId, int flockId, DateTime d, out int? mixInto)
        {
            mixInto = null;
            var st = Db.Str(Db.Scalar(c, t, "SELECT Status FROM dbo.Shed WHERE ShedId = @s", Db.P("@s", shedId)));
            if (st == "Cleaning") return "Destination shed is marked Cleaning. Change its status to Active or Vacant first.";
            if (st == "Quarantine") return "Destination shed is under Quarantine.";
            var others = new List<ShedPosition>();
            bool same = false;
            foreach (var p in Positions(c, t, shedId, d))
                if (p.Available > 0) { if (p.FlockId == flockId) same = true; else others.Add(p); }
            if (others.Count == 0) return null;
            if (others.Count > 1 || same) return "Destination shed already holds more than one flock.";
            string why = LotMixProblem(c, t, flockId, others[0].FlockId);
            if (why != null) return why;
            mixInto = others[0].FlockId;
            return null;
        }

        /// <summary>Null when birds of <paramref name="flockId"/> may be mixed into <paramref name="otherFlockId"/>; otherwise the reason.</summary>
        public static string LotMixProblem(SqlConnection c, SqlTransaction t, int flockId, int otherFlockId)
        {
            var dt = Db.Query(c, t, "SELECT FlockId, FlockCode, HatchDate, FlockType, Status FROM dbo.Flock WHERE FlockId IN (@a, @b)", Db.P("@a", flockId), Db.P("@b", otherFlockId));
            DataRow a = null, b = null;
            foreach (DataRow r in dt.Rows) { if (Db.Int(r["FlockId"]) == flockId) a = r; else b = r; }
            if (a == null || b == null) return "Flock not found.";
            string code = Db.Str(b["FlockCode"]);
            int max = Ctx.Company.LotMixMaxDays;
            if (Db.Str(a["FlockType"]) != Db.Str(b["FlockType"])) return "Destination shed holds " + Db.Str(b["FlockType"]).ToLowerInvariant() + " flock " + code + "; layers and broilers cannot be mixed.";
            int gap = (int)Math.Abs((Convert.ToDateTime(a["HatchDate"]).Date - Convert.ToDateTime(b["HatchDate"]).Date).TotalDays);
            if (max <= 0) return "Destination shed already holds flock " + code + " (lot mixing is switched off in Company Settings).";
            if (gap > max) return "Destination shed holds flock " + code + " whose hatch date is " + gap + " days apart; lot mixing is allowed up to " + max + " days (Company Settings).";
            return null;
        }

        /// <summary>
        /// Flock code after lot mixing: the kept flock's code followed by the joining flock's lot numbers that are not
        /// already in it ("15" + "14" -> "15,14"; "278" + "278,279" -> "278,279"). Null when nothing changes.
        /// </summary>
        public static string MixedFlockCode(SqlConnection c, SqlTransaction t, int keepFlockId, int joinFlockId)
        {
            string keep = Db.Str(Db.Scalar(c, t, "SELECT FlockCode FROM dbo.Flock WHERE FlockId = @f", Db.P("@f", keepFlockId))).Trim();
            string join = Db.Str(Db.Scalar(c, t, "SELECT FlockCode FROM dbo.Flock WHERE FlockId = @f", Db.P("@f", joinFlockId))).Trim();
            var parts = new List<string>();
            foreach (var x in keep.Split(',')) if (x.Trim().Length > 0) parts.Add(x.Trim());
            bool changed = false;
            foreach (var x in join.Split(','))
            {
                var y = x.Trim();
                if (y.Length > 0 && !parts.Exists(z => string.Equals(z, y, StringComparison.OrdinalIgnoreCase))) { parts.Add(y); changed = true; }
            }
            if (!changed) return null;
            string code = string.Join(",", parts.ToArray());
            if (code.Length > 30)
                throw new InvalidOperationException("The mixed flock code '" + code + "' is longer than 30 characters. Shorten flock " + keep + "'s code in Flocks & Placement first.");
            int dup = Db.Int(Db.Scalar(c, t, "SELECT COUNT(*) FROM dbo.Flock WHERE CompanyId = @c AND FlockCode = @code AND FlockId <> @f",
                Db.P("@c", Ctx.CompanyId), Db.P("@code", code), Db.P("@f", keepFlockId)));
            if (dup > 0) throw new InvalidOperationException("Flock code '" + code + "' is already used by another flock. Rename one of them in Flocks & Placement first.");
            return code;
        }

        public static void MarkShedOccupied(SqlConnection c, SqlTransaction t, int shedId)
        {
            Db.Exec(c, t, "UPDATE dbo.Shed SET Status = N'Active' WHERE ShedId = @s AND Status = N'Vacant'", Db.P("@s", shedId));
        }

        public static void MarkShedVacantIfEmpty(SqlConnection c, SqlTransaction t, int shedId)
        {
            int birds = Db.Int(Db.Scalar(c, t, "SELECT ISNULL(SUM(Qty),0) FROM dbo.vBirdMovement WHERE ShedId = @s", Db.P("@s", shedId)));
            if (birds == 0) Db.Exec(c, t, "UPDATE dbo.Shed SET Status = N'Vacant' WHERE ShedId = @s AND Status = N'Active'", Db.P("@s", shedId));
        }
    }
}
