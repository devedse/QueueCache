using System.Buffers.Binary;
using System.Text.RegularExpressions;
using QueueCache.Developer.Verification;
using QueueCache.Operations;

/// <summary>R3/R3a (plan 237): the device-power plan, the Lab power device's reply and the ordering verdicts, on every
/// host. The scenario itself needs the Lab power device on Windows.</summary>
internal static class DevicePowerContracts
{
    private const ulong Off = ulong.MaxValue;

    public static void Run(Action<bool, string> check, Action<Action> reject)
    {
        PlanContracts(check);
        AbiContracts(check, reject);
        OrderingContracts(check, reject);
        var expected = new[] { DevicePowerPlan.HealthyBlock, DevicePowerPlan.SparseBlock, DevicePowerPlan.FailedBlock }
            .Select(DevicePowerPlan.Expected).ToArray();
        check(expected[0].All(b => b == 0x51) && expected[2].All(b => b == 0x53) &&
            expected[1].Select((b, i) => (b, i)).All(x => x.b == (x.i / 512 is 0 or 2 ? 0x52 : 0)),
            "each block's oracle names its block; the sparse block holds sectors 0 and 2 only");
        try { DevicePowerPlan.Expected(0x1000); throw new Exception("An unplanned block had an oracle."); }
        catch (ArgumentOutOfRangeException) { }
        DevicePowerPlan.ValidateChecks([new(DevicePowerPlan.Healthy, "PASS", "x"), new(DevicePowerPlan.HeldFailure, "PASS", "x")]);
        foreach (var checks in new CheckResult[][] { [], [new(DevicePowerPlan.Healthy, "PASS", "x")],
            [new(DevicePowerPlan.Healthy, "PASS", "x"), new(DevicePowerPlan.HeldFailure, "SKIP", "x")],
            [new(DevicePowerPlan.HeldFailure, "PASS", "x"), new(DevicePowerPlan.Healthy, "PASS", "x")] })
            reject(() => DevicePowerPlan.ValidateChecks(checks));
    }

    private static void PlanContracts(Action<bool, string> check)
    {
        var options = new VerificationOptions("", DevicePowerPlan.Suite);
        VerificationPlan.Validate(options);
        foreach (var invalid in new[] { options with { Volume = "Q:" }, options with { DiskSpd = "diskspd.exe" }, options with { CaseFilter = "x" } })
        {
            try { VerificationPlan.Validate(invalid); throw new Exception("Accepted device-power with a volume, DiskSpd or a case filter."); }
            catch (ArgumentException) { }
        }
        check(VerificationPlan.Suites.Contains(DevicePowerPlan.Suite) &&
            VerificationPlan.Integrity(options) is [{ Id: DevicePowerPlan.CaseId, Operation: DevicePowerPlan.Suite, CacheEnabled: null }] &&
            !VerificationPlan.Suites.Where(suite => suite != DevicePowerPlan.Suite).Any(suite =>
                VerificationPlan.Integrity(new VerificationOptions("Q:", suite)).Any(c => c.Operation == DevicePowerPlan.Suite)),
            "plan 237: one immutable device-power case; no other suite installs the Lab power device");
        check(!VerificationPlan.InjectsLabFaults(DevicePowerPlan.Suite) && !VerificationRunner.AllowsSkips(DevicePowerPlan.Suite),
            "device-power owns its device and cache, so it neither restores a volume's lab errors nor allows skips");
    }

    /// <summary>The reply layout is driver/powerlab/powerlab.h's QC_POWER_LAB_STATUS, field for field.</summary>
    private static void AbiContracts(Action<bool, string> check, Action<Action> reject)
    {
        var header = FindHeader();
        var body = Regex.Match(File.ReadAllText(header), @"struct QC_POWER_LAB_STATUS\s*\{(.*?)\};", RegexOptions.Singleline).Groups[1].Value;
        var fields = Regex.Matches(Regex.Replace(body, "//[^\n]*", ""), @"ULONGLONG\s+([^;]+);")
            .SelectMany(m => m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries)).ToArray();
        var decoded = new[] { "Version", "Size" }.Concat(typeof(DevicePowerSample).GetConstructors().Single().GetParameters()
            .Select(p => p.Name!)).ToArray();
        check(fields.Length == DevicePowerPlan.Fields && fields.SequenceEqual(decoded),
            $"the decoded reply follows powerlab.h field for field ({string.Join(",", fields)})");

        var sample = Idle();
        check(DevicePowerPlan.Decode(Encode(sample)) == sample, "a device reply decodes to every field");
        reject(() => DevicePowerPlan.Decode(Encode(sample).AsSpan(0, DevicePowerPlan.ReplyBytes - 8)));
        foreach (var (index, value) in new[] { (0, 2UL), (1, 248UL), (2, 0UL), (3, 4096UL), (4, 4096UL), (19, 2UL), (24, 2UL), (17, 1UL << 32) })
        {
            var bytes = Encode(sample);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(index * 8), value);
            reject(() => DevicePowerPlan.Decode(bytes));
        }
    }

    private static void OrderingContracts(Action<bool, string> check, Action<Action> reject)
    {
        // Healthy: write, flush, then D3; then D0.
        var before = Idle();
        var down = before with { Sequence = 14, LastWrite = 11, LastWriteOffset = 0, LastWriteLength = 4096, LastFlush = 12, D3Arrival = 13, WriteAttempts = 5, FlushAttempts = 1,
            RequestedState = 4, CompletedState = 4, PowerState = 4, CompletionSequence = 14 };
        DevicePowerPlan.ValidateHealthyPowerDown(before, down);
        foreach (var wrong in new[] { down with { LastWrite = 12, LastFlush = 11 }, down with { LastFlush = 13, D3Arrival = 13 },
            down with { WritesWhileD3 = 1 }, down with { FlushesWhileD3 = 1 }, down with { OutstandingAtD3 = 1 },
            down with { CompletionStatus = 0xC0000001 }, down with { Pending = 1 }, down with { CompletedState = 1 },
            down with { PowerState = 1 }, down with { Instance = 8 }, down with { WriteAttempts = 6 }, down with { FlushAttempts = 2 },
            down with { D0Arrival = 13 }, down with { CompletionSequence = 13 }, down with { LastWriteOffset = 0x4000 }, down with { LastWriteLength = 512 } })
            reject(() => DevicePowerPlan.ValidateHealthyPowerDown(before, wrong));
        var up = down with { Sequence = 16, D0Arrival = 15, RequestedState = 1, CompletedState = 1, PowerState = 1, CompletionSequence = 16 };
        DevicePowerPlan.ValidateTransition(down, up, DevicePowerPlan.D0);
        foreach (var wrong in new[] { up with { D3Arrival = 15 }, up with { D0Arrival = 14 }, up with { PowerState = 4 }, up with { WritesWhileD3 = 1 } })
            reject(() => DevicePowerPlan.ValidateTransition(down, wrong, DevicePowerPlan.D0));

        // R3a: the first sparse run held, the other drainer's block failed while it was held, release, the second run, D3.
        var armed = up with { Sequence = 30, WriteAttempts = 10, FlushAttempts = 3, HoldOffset = 0x4000, FailOffset = 0x8000 };
        var held = armed with { Sequence = 33, LastWrite = 32, WriteAttempts = 12, HoldArrival = 31, HoldActive = 1, FailArrival = 32,
            FailCompleted = 33, HoldOffset = Off, FailOffset = Off, Pending = 1, RequestedState = 4 };
        var after = held with { Sequence = 37, HoldActive = 0, HoldCompleted = 34, LastWrite = 35, LastWriteOffset = 0x4400, LastWriteLength = 512, WriteAttempts = 13, D3Arrival = 36,
            CompletedState = 4, PowerState = 4, Pending = 0, CompletionSequence = 37 };
        DevicePowerPlan.ValidateHeldPowerDown(armed, held, after);
        // A power-down that does not wait: D3 during the hold, then the second run below D0.
        var early = held with { D3Arrival = 34, OutstandingAtD3 = 1, PowerState = 4 };
        var overtaken = early with { Sequence = 38, HoldActive = 0, HoldCompleted = 36, LastWrite = 37, WriteAttempts = 13,
            WritesWhileD3 = 1, CompletedState = 4, Pending = 0, CompletionSequence = 35 };
        reject(() => DevicePowerPlan.ValidateHeldPowerDown(armed, early, overtaken));
        reject(() => DevicePowerPlan.ValidateHeldPowerDown(armed, held, overtaken));
        foreach (var wrong in new[] { after with { OutstandingAtD3 = 1 }, after with { D3Arrival = 34, HoldCompleted = 35, LastWrite = 33 },
            after with { WriteAttempts = 12, LastWrite = 32 }, after with { FlushAttempts = 4 }, after with { HoldTimeouts = 1 },
            after with { WritesWhileD3 = 1 }, after with { HoldCompleted = 33 }, after with { CompletionStatus = 0xC0000185 },
            after with { LastWriteOffset = 0x8000, LastWriteLength = 4096 }, after with { LastWriteLength = 1024 } })
            reject(() => DevicePowerPlan.ValidateHeldPowerDown(armed, held, wrong));
        foreach (var wrong in new[] { held with { HoldActive = 0 }, held with { FailCompleted = 31, HoldArrival = 32 },
            held with { FailWaitTimeouts = 1 }, held with { HoldTimeouts = 1 }, held with { HoldOffset = 0x4000 }, held with { HoldArrival = 0 } })
            reject(() => DevicePowerPlan.ValidateHeldPowerDown(armed, wrong, after));
        check(true, "R3a ordering: D3 only after the held run, its second run and no outstanding write; early D3 rejected");
    }

    private static DevicePowerSample Idle() => new(7, DevicePowerPlan.Capacity, DevicePowerPlan.Sector, 10, 9, 0, 0, 0, 4, 0, 0, 0, 0,
        0, 0, 0, 1, 0, 0, Off, Off, 0, 0, 0, 0, 0, 0, 0, 0x2000, 4096);

    private static byte[] Encode(DevicePowerSample sample)
    {
        var values = new ulong[] { 1, DevicePowerPlan.ReplyBytes }.Concat(typeof(DevicePowerSample).GetConstructors().Single().GetParameters()
            .Select(p => (ulong)typeof(DevicePowerSample).GetProperty(p.Name!)!.GetValue(sample)!)).ToArray();
        var bytes = new byte[values.Length * 8];
        for (var i = 0; i < values.Length; ++i)
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8), values[i]);
        return bytes;
    }

    private static string FindHeader()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var header = Path.Combine(directory.FullName, "driver", "powerlab", "powerlab.h");
            if (File.Exists(header)) return header;
        }
        throw new FileNotFoundException("driver/powerlab/powerlab.h was not found above the test binaries.");
    }
}
