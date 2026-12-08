using System.Text.Json;

namespace Qcmp;

/// <summary>
/// Fields stuck just short of complete. A field completes when every carrot was sold; in a shared game a carrot can be
/// lost on the way (a friend's robot or a friend's world was reset while it held dug carrots, before 1.0.1 robots
/// weren't shared). Then every carrot is out of the ground but the field never reaches its total. The host watches for
/// that: a field with every carrot pulled, a few carrots short, and no progress for a while counts the missing ones as
/// sold, for everyone. A carrot someone still carries sells normally afterwards (the field just caps at its total).
/// </summary>
internal static unsafe partial class Sync
{
    /// <summary>Seconds without progress before a stuck field is settled (QCMP_FIELD_SETTLE for tests).</summary>
    public static float StuckFieldSeconds =
        float.TryParse(Environment.GetEnvironmentVariable("QCMP_FIELD_SETTLE"), out var s) && s > 0 ? s : 120f;
    /// <summary>Seconds without progress before a field short by more than a handful is settled.</summary>
    public static float BigGapSeconds =
        float.TryParse(Environment.GetEnvironmentVariable("QCMP_FIELD_SETTLE_BIG"), out var b) && b > 0 ? b : 300f;
    private static float _nextFieldCheck, _nextFieldReport;
    private static readonly Dictionary<int, (int pulled, int sold, float since)> _fieldWatch = new();
    public static int FieldsSettled;

    /// <summary>How many carrots a stuck field may be short and still be settled: a handful, never a real backlog.</summary>
    private static int SettleLimit(int total) => Math.Max(5, total / 200);

    private static void FieldTick()
    {
        if (_net == null || !_net.IsHost || WorldBusy()) return;
        float now = Unity.RealTime;
        if (now < _nextFieldCheck) return;
        _nextFieldCheck = now + 5f;
        bool report = now >= _nextFieldReport;
        if (report) _nextFieldReport = now + 300f;
        var unfinished = new List<string>();
        foreach (var f in FindAll(_fieldClass))
        {
            int id = *(int*)(f + _fieldIdOff);
            int total = Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_fieldGetTotal, f));
            int pulled = Il2Cpp.UnboxValue<int>(Il2Cpp.Invoke(_fieldGetPulled, f));
            int sold = *(int*)(f + _fieldTargetOff);
            int missing = total - sold;
            if (report && total > 0 && missing > 0 && pulled > 0) unfinished.Add($"{id}:{pulled}/{sold}/{total}");
            // A short field settles after StuckFieldSeconds; a field short by more (carrots a grenade blast threw into
            // the walls or under the floor, mostly underground, before 1.0.6) after BigGapSeconds without progress.
            if (total <= 0 || pulled < total || missing <= 0)
            {
                _fieldWatch.Remove(id);
                continue;
            }
            if (!_fieldWatch.TryGetValue(id, out var seen) || seen.pulled != pulled || seen.sold != sold)
            {
                _fieldWatch[id] = (pulled, sold, now);
                continue;
            }
            if (now - seen.since < (missing > SettleLimit(total) ? BigGapSeconds : StuckFieldSeconds)) continue;
            _fieldWatch.Remove(id);
            Log.Info($"field {id}: all {total} carrots pulled but {sold} sold for {now - seen.since:0} s: counting the {missing} lost carrot(s) as sold");
            Il2Cpp.Invoke(_fieldAddCollect, f, (nint)(&missing)); // the AddCollect hook tells the others
            FieldsSettled++;
            Chat.Notice($"{missing} carrot{(missing == 1 ? "" : "s")} of a field got lost on the way: counted as sold, so the field can finish.");
        }
        if (unfinished.Count > 0) Log.Info($"unfinished fields (id:pulled/sold/total): {string.Join(' ', unfinished)}");
    }

    private static void WriteFieldRepair(Utf8JsonWriter w) => w.WriteNumber("fields_settled", FieldsSettled);
}
