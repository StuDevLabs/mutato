namespace PoisonedCache;

// POISONED-CACHE fixture (#568).
//
// The rate table is built on its first read and kept for the life of the process. Scale runs on every
// call, so its mutants are no first-touch hazard and run in warm lanes. But the table keeps what Scale
// returned while the first reader built it: when a Scale mutant is active then, every later run of
// Lookup_reads_the_table in that process fails, whatever mutant is active.
//
// The guard in Lookup can't fire (the table holds only positive rates), so its '<' -> '<=' mutant is
// equivalent and survives a clean worker. Run after a Scale mutant in the same worker, it is killed by
// the poisoned table: the false kill a run's first reading of a warm lane makes, which a second run with
// a different order corrects.
public static class Rates
{
    private static int[]? s_table;

    public static int Scale(int x) => x * 3;

    public static int Lookup(int i)
    {
        var table = s_table ??= [Scale(1), Scale(2)];
        var v = table[i];
        if (v < 0)
        {
            throw new InvalidOperationException("negative rate");
        }

        return v;
    }
}
