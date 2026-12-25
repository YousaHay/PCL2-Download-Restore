using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

class DeveloperGateTests
{
    static int passed;

    static void Assert(bool value, string name)
    {
        if (!value) throw new Exception(name);
        passed++;
        Console.WriteLine("PASS " + name);
    }

    static byte[] Read(string path)
    {
        return File.ReadAllBytes(path);
    }

    static string Hash(byte[] bytes)
    {
        using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
    }

    static bool IsDeveloperKeyCall(Instruction instruction)
    {
        IMethod method = instruction.Operand as IMethod;
        return instruction.OpCode == OpCodes.Call && method != null && method.Name == "get_HasDeveloperKey"
            && method.DeclaringType != null && method.DeclaringType.Name == "ModSecret";
    }

    static bool IsForcedTrueGate(IList<Instruction> body, int index)
    {
        if (index < 0 || index + 5 >= body.Count) return false;
        if (body[index].OpCode != OpCodes.Ldc_I4_1) return false;
        for (int n = 1; n <= 4; n++) if (body[index + n].OpCode != OpCodes.Nop) return false;
        return body[index + 5].OpCode.FlowControl == FlowControl.Cond_Branch;
    }

    static MethodDef UniqueMethod(ModuleDefMD module, string typeName, string methodName, int parameterCount)
    {
        return module.GetTypes().Where(t => t.Name == typeName).SelectMany(t => t.Methods)
            .Single(m => m.Name == methodName && m.HasBody && m.MethodSig != null && m.MethodSig.Params.Count == parameterCount);
    }

    static object Invoke(Type patcher, string method, params object[] arguments)
    {
        try
        {
            return patcher.GetMethod(method, BindingFlags.Public | BindingFlags.Static).Invoke(null, arguments);
        }
        catch (TargetInvocationException ex)
        {
            if (ex.InnerException != null) throw ex.InnerException;
            throw;
        }
    }

    static int IntProperty(object value, string property)
    {
        return (int)value.GetType().GetProperty(property).GetValue(value, null);
    }

    static int Main(string[] args)
    {
        try
        {
            if (args.Length != 3)
            {
                Console.Error.WriteLine("usage: DeveloperGateTests <tool.exe> <original-pcl.exe> <new-test-output.exe>");
                return 2;
            }
            string toolPath = Path.GetFullPath(args[0]);
            string originalPath = Path.GetFullPath(args[1]);
            string outputPath = Path.GetFullPath(args[2]);
            if (String.Equals(originalPath, outputPath, StringComparison.OrdinalIgnoreCase)) throw new Exception("Test output must differ from input");
            if (File.Exists(outputPath)) File.Delete(outputPath);

            byte[] original = Read(originalPath);
            string originalHash = Hash(original);
            Assembly tool = Assembly.LoadFrom(toolPath);
            Type patcher = tool.GetType("Patcher", true);

            object originalPlan = Invoke(patcher, "Analyze", originalPath);
            Assert(IntProperty(originalPlan, "ChangeCount") == 5, "Locates five download and modpack gates");
            Assert(IntProperty(originalPlan, "ModpackChangeCount") == 3, "Classifies three of them as modpack gates");
            Assert((bool)Invoke(patcher, "Check", originalPath), "Original launcher reports repair available");

            Invoke(patcher, "Patch", originalPath, outputPath);
            byte[] patched = Read(outputPath);
            Assert(Hash(Read(originalPath)) == originalHash, "Original file remains unchanged");
            Assert(!(bool)Invoke(patcher, "Check", outputPath), "Patched launcher reports already handled");
            object repairedPlan = Invoke(patcher, "Analyze", outputPath);
            Assert(IntProperty(repairedPlan, "ChangeCount") == 0, "Repatch analysis finds zero remaining gates");
            Assert(IntProperty(repairedPlan, "ModpackChangeCount") == 0, "Repatch analysis finds zero remaining modpack gates");

            bool repeatedBlocked = false;
            try { Invoke(patcher, "Patch", originalPath, outputPath); }
            catch (IOException ex) { repeatedBlocked = ex.Message.Contains("已经存在"); }
            Assert(repeatedBlocked, "Existing repaired output is not overwritten");

            string patchedHash = Hash(patched);
            bool overwriteBlocked = false;
            try { Invoke(patcher, "Patch", outputPath, outputPath); }
            catch (InvalidOperationException ex) { overwriteBlocked = ex.Message.Contains("不能覆盖"); }
            Assert(overwriteBlocked && Hash(Read(outputPath)) == patchedHash, "Patched launcher itself is not overwritten");

            string rejectedPath = outputPath + ".unexpected.exe";
            if (File.Exists(rejectedPath)) File.Delete(rejectedPath);
            bool secondRepairBlocked = false;
            try { Invoke(patcher, "Patch", outputPath, rejectedPath); }
            catch (InvalidOperationException ex) { secondRepairBlocked = ex.Message.Contains("无需处理"); }
            Assert(secondRepairBlocked && !File.Exists(rejectedPath), "Second repair is rejected without writing a new file");

            string[] targetTypes = { "PageDownloadInstall", "PageDownloadModify", "ModModpack", "ModModpack", "PageDownloadResourceDetail" };
            string[] targetMethods = { "LoaderInit", "LoadInstanceFinished", "ModpackInstall", "ModpackInstall", "InitializeStackResourceVersions" };
            int[] parameterCounts = { 0, 1, 0, 3, 1 };
            var regions = new List<int>();
            using (ModuleDefMD originalModule = ModuleDefMD.Load(original))
            {
                for (int target = 0; target < targetMethods.Length; target++)
                {
                    MethodDef method = UniqueMethod(originalModule, targetTypes[target], targetMethods[target], parameterCounts[target]);
                    Instruction call = method.Body.Instructions.Single(IsDeveloperKeyCall);
                    int header = checked((int)originalModule.Metadata.PEImage.ToFileOffset(method.RVA));
                    int headerSize;
                    if ((original[header] & 3) == 2) headerSize = 1;
                    else if ((original[header] & 3) == 3) headerSize = (original[header + 1] >> 4) * 4;
                    else throw new Exception("Unexpected method header for " + targetTypes[target] + "." + targetMethods[target]);
                    int offset = checked(header + headerSize + (int)call.Offset);
                    byte[] token = BitConverter.GetBytes(((IMethod)call.Operand).MDToken.Raw);
                    Assert(original[offset] == 0x28 && original.Skip(offset + 1).Take(4).SequenceEqual(token),
                        "Original call located at file offset " + offset + " for " + targetMethods[target] + "/" + parameterCounts[target]);
                    regions.Add(offset);
                }
            }

            regions.Sort();
            Assert(regions.Count == 5 && regions.Zip(regions.Skip(1), (left, right) => right - left).All(gap => gap > 8), "Five non-overlapping gate regions");
            Assert(patched.Length == original.Length, "Patched file keeps the exact original size");
            bool[] insideGate = new bool[original.Length];
            foreach (int offset in regions) for (int n = 0; n < 5; n++) insideGate[offset + n] = true;
            bool onlyGatesDiffer = true;
            for (int index = 0; index < original.Length; index++)
                if (!insideGate[index] && original[index] != patched[index]) onlyGatesDiffer = false;
            Assert(onlyGatesDiffer, "All bytes outside five gate calls are identical");
            foreach (int offset in regions)
                Assert(patched[offset] == 0x17 && patched[offset + 1] == 0 && patched[offset + 2] == 0 && patched[offset + 3] == 0 && patched[offset + 4] == 0,
                    "Gate at " + offset + " is ldc.i4.1 followed by four NOPs");

            using (ModuleDefMD patchedModule = ModuleDefMD.Load(patched))
            {
                for (int target = 0; target < targetMethods.Length; target++)
                {
                    MethodDef method = UniqueMethod(patchedModule, targetTypes[target], targetMethods[target], parameterCounts[target]);
                    IList<Instruction> body = method.Body.Instructions;
                    Assert(!body.Any(IsDeveloperKeyCall), "Direct gate call removed from " + targetTypes[target] + "." + targetMethods[target] + "/" + parameterCounts[target]);
                    int forced = 0;
                    for (int index = 0; index < body.Count; index++) if (IsForcedTrueGate(body, index)) forced++;
                    Assert(forced == 1, "Forced-true branch guard present in " + targetTypes[target] + "." + targetMethods[target] + "/" + parameterCounts[target]);
                }
                int remainingCalls = patchedModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody)
                    .Sum(m => m.Body.Instructions.Count(IsDeveloperKeyCall));
                Assert(remainingCalls == 1, "Unrelated drag-drop error handler remains untouched");
            }

            Console.WriteLine("TOTAL " + passed + " passed");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.GetType().FullName + ": " + ex.Message);
            if (ex.InnerException != null) Console.WriteLine("inner " + ex.InnerException.GetType().FullName + ": " + ex.InnerException.Message);
            Console.WriteLine(ex.StackTrace);
            return 1;
        }
    }
}
