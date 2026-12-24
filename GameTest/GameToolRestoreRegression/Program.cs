using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;

internal static class Program
{
    private static readonly Type DialogType = Type.GetType("Game.Tool.GameDataSafetyDialog, GameTool", throwOnError: true)!;
    private static readonly MethodInfo Inspect = DialogType.GetMethod("InspectArchive", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo Restore = DialogType.GetMethod("RestoreFilesTransactional", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo StreamsEqual = DialogType.GetMethod("StreamsEqual", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static int passed;

    [STAThread]
    private static int Main()
    {
        try
        {
            Run("정상 선택 복원", NormalRestore);
            Run("검사 이후 원본 변경 차단", ChangedTarget);
            Run("검사 이후 ZIP 변경 차단", ChangedArchive);
            Run("복원 준비 실패 시 원본 보존", Rollback);
            Run("ZIP 경로 탈출 차단", UnsafePath);
            Run("ZIP 중복 경로 차단", DuplicatePath);
            Run("검사 후 새 대상 파일 보호", CreatedTargetAfterInspection);
            Run("스트림 부분 읽기 비교", PartialStreamReads);
            Console.WriteLine($"PASS: {passed} tests");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void Run(string title, Action test)
    {
        test();
        passed++;
        Console.WriteLine("PASS " + title);
    }

    private static void InWorkspace(Action<string, string, object> test)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "GameToolRestoreTests-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(workspace, "GameData");
        Directory.CreateDirectory(data);
        var archive = Path.Combine(workspace, "backup.zip");
        try
        {
            using var dialog = (IDisposable)Activator.CreateInstance(DialogType,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
                new object[] { data }, null)!;
            test(data, archive, dialog);
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    private static void MakeZip(string path, params (string name, string content)[] files)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(content);
        }
    }

    private static IList InspectEntries(object dialog, string archive)
    {
        try { return (IList)Inspect.Invoke(dialog, new object[] { archive })!; }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    private static void Apply(object dialog, string archive, IList entries)
    {
        // InspectArchive returns the private List<RestoreEntry> required by Restore.
        // Keep the original object; do not copy it into a non-generic collection.
        var parameterType = Restore.GetParameters()[1].ParameterType;
        if (!parameterType.IsInstanceOfType(entries))
            throw new InvalidOperationException("Unexpected restore entry collection type.");
        try { Restore.Invoke(dialog, new object[] { archive, entries }); }
        catch (TargetInvocationException ex) { throw ex.InnerException!; }
    }

    private static void MustFail(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new Exception("Expected restore failure");
    }

    private static void NormalRestore() => InWorkspace((data, archive, dialog) =>
    {
        File.WriteAllText(Path.Combine(data, "a.json"), "old");
        MakeZip(archive, ("a.json", "new"), ("b.json", "created"));
        var entries = InspectEntries(dialog, archive);
        Apply(dialog, archive, entries);
        Check(File.ReadAllText(Path.Combine(data, "a.json")) == "new");
        Check(File.ReadAllText(Path.Combine(data, "b.json")) == "created");
    });

    private static void ChangedTarget() => InWorkspace((data, archive, dialog) =>
    {
        var target = Path.Combine(data, "a.json");
        File.WriteAllText(target, "old");
        MakeZip(archive, ("a.json", "new"));
        var entries = InspectEntries(dialog, archive);
        File.WriteAllText(target, "external-edit");
        MustFail(() => Apply(dialog, archive, entries));
        Check(File.ReadAllText(target) == "external-edit");
    });

    private static void ChangedArchive() => InWorkspace((data, archive, dialog) =>
    {
        var target = Path.Combine(data, "a.json");
        File.WriteAllText(target, "old");
        MakeZip(archive, ("a.json", "new"));
        var entries = InspectEntries(dialog, archive);
        File.Delete(archive);
        MakeZip(archive, ("a.json", "tampered"));
        MustFail(() => Apply(dialog, archive, entries));
        Check(File.ReadAllText(target) == "old");
    });

    private static void Rollback() => InWorkspace((data, archive, dialog) =>
    {
        var first = Path.Combine(data, "a.json");
        File.WriteAllText(first, "old");
        Directory.CreateDirectory(Path.Combine(data, "b.json"));
        MakeZip(archive, ("a.json", "new"), ("b.json", "cannot-overwrite-directory"));
        // A conflicting directory may be rejected during inspection or staging.
        MustFail(() =>
        {
            var entries = InspectEntries(dialog, archive);
            Apply(dialog, archive, entries);
        });
        Check(File.ReadAllText(first) == "old");
    });

    private static void UnsafePath() => InWorkspace((data, archive, dialog) =>
    {
        MakeZip(archive, ("../outside.json", "bad"));
        MustFail(() => InspectEntries(dialog, archive));
    });

    private static void DuplicatePath() => InWorkspace((data, archive, dialog) =>
    {
        MakeZip(archive, ("a.json", "one"), ("A.json", "two"));
        MustFail(() => InspectEntries(dialog, archive));
    });

    private static void CreatedTargetAfterInspection() => InWorkspace((data, archive, dialog) =>
    {
        MakeZip(archive, ("new.json", "from-backup"));
        var entries = InspectEntries(dialog, archive);
        var target = Path.Combine(data, "new.json");
        File.WriteAllText(target, "external-create");
        MustFail(() => Apply(dialog, archive, entries));
        Check(File.ReadAllText(target) == "external-create");
    });

    private sealed class LimitedReadStream : MemoryStream
    {
        private readonly int limit;
        public LimitedReadStream(byte[] bytes, int limit) : base(bytes, writable: false) => this.limit = limit;
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, limit));
        public override int Read(Span<byte> buffer) =>
            base.Read(buffer.Slice(0, Math.Min(buffer.Length, limit)));
    }

    private static void PartialStreamReads()
    {
        var bytes = Enumerable.Range(0, 150_000).Select(x => (byte)(x % 251)).ToArray();
        using var a = new LimitedReadStream(bytes, 7);
        using var b = new LimitedReadStream(bytes, 8192);
        Check((bool)StreamsEqual.Invoke(null, new object[] { a, b })!);
        var changed = (byte[])bytes.Clone();
        changed[100_000] ^= 0xFF;
        using var c = new LimitedReadStream(bytes, 11);
        using var d = new LimitedReadStream(changed, 23);
        Check(!(bool)StreamsEqual.Invoke(null, new object[] { c, d })!);
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Assertion failed");
    }
}
