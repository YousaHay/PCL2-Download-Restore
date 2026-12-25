using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

public static class LibraryBootstrap
{
    static readonly object Sync = new object();
    static bool installed;
    public static void Install()
    {
        lock (Sync)
        {
            if (installed) return;
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e)
            {
                if (new AssemblyName(e.Name).Name != "dnlib") return null;
                using (Stream stream = typeof(LibraryBootstrap).Assembly.GetManifestResourceStream("Embedded.dnlib.dll"))
                using (MemoryStream buffer = new MemoryStream())
                {
                    if (stream == null) throw new FileNotFoundException("工具内嵌的 dnlib 缺失，请重新解压工具。");
                    stream.CopyTo(buffer);
                    return Assembly.Load(buffer.ToArray());
                }
            };
            installed = true;
        }
    }
}

public sealed class AnalysisResult
{
    public string Version { get; internal set; }
    public string Detail { get; internal set; }
    public int ChangeCount { get { return Changes.Count + (ModpackRebuild ? ModpackChanges : 0); } }
    public int ModpackChangeCount { get { return ModpackChanges; } }
    internal int ModpackChanges;
    internal bool ModpackRebuild;
    internal readonly List<ByteChange> Changes = new List<ByteChange>();
}

internal sealed class ByteChange
{
    internal int Offset;
    internal byte[] Before, After;
}

public static class Patcher
{
    public static string Hash(byte[] bytes)
    {
        using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
    }
    static byte[] Read(string path)
    {
        using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (file.Length < 64 || file.Length > Int32.MaxValue) throw new InvalidOperationException("文件过小或过大，无法读取为 PCL .NET 启动器。");
            byte[] data = new byte[(int)file.Length];
            int total = 0, count;
            while (total < data.Length && (count = file.Read(data, total, data.Length - total)) > 0) total += count;
            if (total != data.Length) throw new IOException("文件读取不完整，请重新选择。");
            return data;
        }
    }
    public static bool Check(string path) { return Analyze(path).ChangeCount > 0; }
    public static AnalysisResult Analyze(string path)
    {
        LibraryBootstrap.Install();
        return AnalyzeBytes(Read(path));
    }
    static InvalidOperationException Unsupported(string reason)
    {
        return new InvalidOperationException("无法自动定位：" + reason + "。未修改任何文件。");
    }
    static bool CallNamed(Instruction i, string name)
    {
        IMethod method = i.Operand as IMethod;
        return (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && method != null && method.Name == name;
    }
    static bool IsDeveloperKeyCall(Instruction i)
    {
        IMethod method = i.Operand as IMethod;
        return i.OpCode == OpCodes.Call && method != null && method.Name == "get_HasDeveloperKey"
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
        MethodDef[] matches = module.GetTypes().Where(t => t.Name == typeName).SelectMany(t => t.Methods)
            .Where(m => m.Name == methodName && m.HasBody && m.MethodSig != null && m.MethodSig.Params.Count == parameterCount).ToArray();
        if (matches.Length != 1) throw Unsupported("未找到唯一的 " + typeName + "." + methodName + "（" + parameterCount + " 参数）");
        return matches[0];
    }
    static bool HasModernDeveloperRestriction(ModuleDefMD module)
    {
        string[] targetTypes = { "PageDownloadInstall", "PageDownloadModify", "ModModpack", "PageDownloadResourceDetail" };
        foreach (TypeDef type in module.GetTypes())
        {
            bool target = targetTypes.Any(n => n == type.Name.ToString());
            foreach (MethodDef method in type.Methods)
            {
                if (!method.HasBody) continue;
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    if (instruction.OpCode == OpCodes.Ldstr && ((string)instruction.Operand).StartsWith("PCL 不再提供 MC 下载功能", StringComparison.Ordinal)) return true;
                    if (target && IsDeveloperKeyCall(instruction)) return true;
                }
            }
        }
        return false;
    }
    // Newer PCL builds gate each entry directly on ModSecret.HasDeveloperKey. Replace that five-byte
    // call with "true" and four NOPs, preserving surrounding branches, exception regions and stack shape.
    static bool PatchDeveloperGate(ModuleDefMD module, byte[] bytes, AnalysisResult result, MethodDef method, string label, bool required)
    {
        IList<Instruction> body = method.Body.Instructions;
        Instruction[] calls = body.Where(IsDeveloperKeyCall).ToArray();
        if (calls.Length > 1) throw Unsupported(label + "包含多个开发者密钥判断，无法安全确定修补位置");
        if (calls.Length == 1)
        {
            Instruction call = calls[0];
            if (call.GetSize() != 5) throw Unsupported(label + "的开发者密钥调用长度发生变化");
            int offset = checked(CodeOffset(module, method, bytes) + (int)call.Offset);
            AddChange(result, bytes, offset, 5, new byte[] { 0x17, 0x00, 0x00, 0x00, 0x00 });
            return true;
        }
        int alreadyPatched = 0;
        for (int n = 0; n < body.Count; n++) if (IsForcedTrueGate(body, n)) alreadyPatched++;
        if (alreadyPatched == 1) return false;
        if (alreadyPatched > 1) throw Unsupported(label + "包含多个已处理门控，无法确认状态");
        if (required) throw Unsupported(label + "的下载限制结构发生变化");
        return false;
    }
    static void RepairDeveloperRestrictions(ModuleDefMD module, byte[] bytes, AnalysisResult result)
    {
        MethodDef loader = UniqueMethod(module, "PageDownloadInstall", "LoaderInit", 0);
        MethodDef entry = UniqueMethod(module, "ModModpack", "ModpackInstall", 0);
        MethodDef dispatcher = UniqueMethod(module, "ModModpack", "ModpackInstall", 3);
        MethodDef online = UniqueMethod(module, "PageDownloadResourceDetail", "InitializeStackResourceVersions", 1);
        MethodDef modify = module.GetTypes().Where(t => t.Name == "PageDownloadModify").SelectMany(t => t.Methods)
            .FirstOrDefault(m => m.Name == "LoadInstanceFinished" && m.HasBody && m.MethodSig != null && m.MethodSig.Params.Count == 1);

        bool loaderChanged = PatchDeveloperGate(module, bytes, result, loader, "下载页面初始化", true);
        bool modifyChanged = modify != null && PatchDeveloperGate(module, bytes, result, modify, "版本修改页入口", false);
        int modpackChanged = 0;
        if (PatchDeveloperGate(module, bytes, result, entry, "整合包本地导入入口", true)) modpackChanged++;
        if (PatchDeveloperGate(module, bytes, result, dispatcher, "整合包安装分发逻辑", true)) modpackChanged++;
        if (PatchDeveloperGate(module, bytes, result, online, "资源详情页在线安装按钮", true)) modpackChanged++;
        result.ModpackChanges = modpackChanged;

        bool anythingChanged = result.Changes.Count > 0;
        result.Detail = (loaderChanged ? "已定位新版原版下载限制，可生成副本。" : (anythingChanged ? "原版下载页已使用正常入口。" : "下载页面已恢复正常，无需重复处理。")) + "\n" +
            (modifyChanged ? "同时恢复版本修改页的原版入口。" : "版本修改页入口已正常或无需处理。") + "\n" +
            (modpackChanged > 0 ? "整合包：将恢复本地导入、拖入和在线安装入口。" : "整合包：入口已恢复正常或无需处理。");
    }
    static bool LoadsField(Instruction i, FieldDef field)
    {
        IField reference = i.Operand as IField;
        return i.OpCode == OpCodes.Ldsfld && reference != null && reference.MDToken == field.MDToken;
    }
    static int CodeOffset(ModuleDefMD module, MethodDef method, byte[] bytes)
    {
        int header = checked((int)module.Metadata.PEImage.ToFileOffset(method.RVA));
        if (header < 0 || header + 2 > bytes.Length) throw Unsupported("方法头越界");
        int length;
        if ((bytes[header] & 3) == 2) length = 1;
        else if ((bytes[header] & 3) == 3) length = (bytes[header + 1] >> 4) * 4;
        else throw Unsupported("不是可识别的 IL 方法体");
        if (length != 1 && length < 12) throw Unsupported("方法头不完整");
        return checked(header + length);
    }
    static void AddChange(AnalysisResult result, byte[] bytes, int start, int count, byte[] replacement)
    {
        if (count < replacement.Length || start < 0 || start > bytes.Length - count) throw Unsupported("修补区域越界");
        if (result.Changes.Any(c => start < c.Offset + c.Before.Length && c.Offset < start + count)) throw Unsupported("修补区域重叠");
        byte[] after = new byte[count];
        Array.Copy(replacement, after, replacement.Length);
        result.Changes.Add(new ByteChange { Offset = start, Before = bytes.Skip(start).Take(count).ToArray(), After = after });
    }
    static bool Inside(Instruction instruction, uint start, uint end)
    {
        return instruction != null && instruction.Offset > start && instruction.Offset < end;
    }
    static void ValidateRegion(MethodDef method, uint start, uint end)
    {
        foreach (Instruction i in method.Body.Instructions)
        {
            if (i.Offset >= start && i.Offset < end) continue;
            Instruction target = i.Operand as Instruction;
            IList<Instruction> targets = i.Operand as IList<Instruction>;
            if (Inside(target, start, end) || (targets != null && targets.Any(t => Inside(t, start, end))))
                throw Unsupported("其他分支跳入待替换代码中间");
        }
        foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
            if (new[] { handler.TryStart, handler.TryEnd, handler.HandlerStart, handler.HandlerEnd, handler.FilterStart }.Any(i => Inside(i, start, end)))
                throw Unsupported("异常处理边界位于待替换代码内");
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static AnalysisResult AnalyzeBytes(byte[] bytes)
    {
        ModuleDefMD module;
        try { module = ModuleDefMD.Load(bytes); }
        catch (Exception ex) { throw new InvalidOperationException("无法读取为 .NET 程序：" + ex.Message); }
        using (module)
        {
            TypeDef[] pages = module.GetTypes().Where(t => t.Name == "PageDownloadInstall").ToArray();
            if (pages.Length != 1) throw Unsupported("未找到唯一的 PCL 下载页面，可能使用了不同结构或混淆");
            TypeDef page = pages[0];
            MethodDef[] initializers = page.Methods.Where(m => m.Name == "LoaderInit" && m.HasBody && m.Body.Instructions.Any(i => CallNamed(i, "PageLoaderInit"))).ToArray();
            if (initializers.Length != 1) throw Unsupported("下载页面初始化方法不匹配");
            MethodDef init = initializers[0];
            FieldDef[] loaders = module.GetTypes().Where(t => t.Name == "ModDownload").SelectMany(t => t.Fields)
                .Where(f => f.Name == "DlClientListLoader" && f.IsStatic && f.FieldSig != null && f.FieldSig.Type.FullName.Contains("LoaderTask`2") && f.FieldSig.Type.FullName.Contains("DlClientListResult")).ToArray();
            if (loaders.Length != 1) throw Unsupported("未找到唯一的原版版本列表加载器");
            FieldDef loader = loaders[0];
            AnalysisResult result = new AnalysisResult { Version = module.Assembly == null ? "未知" : module.Assembly.Version.ToString() };
            if (HasModernDeveloperRestriction(module))
            {
                RepairDeveloperRestrictions(module, bytes, result);
                return result;
            }
            IList<Instruction> instructions = init.Body.Instructions;
            Instruction[] markers = instructions.Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "关闭下载").ToArray();
            if (markers.Length > 1) throw Unsupported("关闭下载代码出现多次，无法确定修补位置");
            if (markers.Length == 1)
            {
                int first = instructions.IndexOf(markers[0]);
                int last = -1;
                for (int n = first + 1; n < instructions.Count; n++)
                {
                    Instruction i = instructions[n];
                    IMethod constructor = i.Operand as IMethod;
                    if (i.OpCode == OpCodes.Newobj && constructor != null && constructor.DeclaringType.FullName == loader.FieldSig.Type.FullName)
                    {
                        if (constructor.MethodSig == null || constructor.MethodSig.Params.Count != 4) throw Unsupported("受限加载器构造参数发生变化");
                        last = n; break;
                    }
                    // This block may construct a delegate, read/cache a closure, and branch internally.
                    if (!(i.OpCode == OpCodes.Nop || i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Stsfld || i.OpCode == OpCodes.Ldftn ||
                        i.OpCode == OpCodes.Ldnull || i.OpCode == OpCodes.Dup || i.IsLdcI4() || i.OpCode.FlowControl == FlowControl.Branch ||
                        i.OpCode.FlowControl == FlowControl.Cond_Branch || (i.OpCode == OpCodes.Newobj && constructor != null && constructor.DeclaringType.FullName.StartsWith("System.Action`1<"))))
                        throw Unsupported("受限加载器中含有无法识别的指令 " + i.OpCode.Name);
                }
                if (last < 0) throw Unsupported("未找到受限加载器的构造调用");
                uint start = markers[0].Offset;
                uint end = instructions[last].Offset + (uint)instructions[last].GetSize();
                ValidateRegion(init, start, end);
                byte[] replacement = new byte[5]; replacement[0] = 0x7e;
                Array.Copy(BitConverter.GetBytes(loader.MDToken.Raw), 0, replacement, 1, 4);
                AddChange(result, bytes, CodeOffset(module, init, bytes) + (int)start, checked((int)(end - start)), replacement);
            }
            else if (!instructions.Any(i => LoadsField(i, loader)))
                throw Unsupported("未发现已知限制模式，也未确认下载页使用正常加载器");

            string extra = "版本修改页未找到或结构不同，未改动该入口。";
            var visibilitySites = new List<Tuple<MethodDef, Instruction>>();
            foreach (TypeDef type in module.GetTypes().Where(t => t.Name == "PageDownloadModify"))
            foreach (MethodDef method in type.Methods.Where(m => m.HasBody))
            {
                IList<Instruction> body = method.Body.Instructions;
                for (int n = 0; n < body.Count; n++)
                {
                    if (!CallNamed(body[n], "get_CardMinecraft")) continue;
                    int constant = n + 1;
                    while (constant < body.Count && body[constant].OpCode == OpCodes.Nop) constant++;
                    if (constant >= body.Count || !body[constant].IsLdcI4()) continue;
                    int setter = constant + 1;
                    while (setter < body.Count && body[setter].OpCode == OpCodes.Nop) setter++;
                    if (setter < body.Count && CallNamed(body[setter], "set_Visibility")) visibilitySites.Add(Tuple.Create(method, body[constant]));
                }
            }
            if (visibilitySites.Count == 1)
            {
                var site = visibilitySites[0];
                int visibility = site.Item2.GetLdcI4Value();
                if (visibility == 2)
                {
                    AddChange(result, bytes, CodeOffset(module, site.Item1, bytes) + (int)site.Item2.Offset, site.Item2.GetSize(), new byte[] { 0x16 });
                    extra = "同时恢复版本修改页的原版入口。";
                }
                else if (visibility == 0) extra = "版本修改页的原版入口已可见。";
            }
            ModpackRepair.Plan modpack = ModpackRepair.Inspect(module);
            result.ModpackChanges = modpack.Count;
            result.ModpackRebuild = modpack.Count > 0;
            result.Detail = (markers.Length == 1 ? "已定位原版下载限制，可生成副本。" : "原版下载页已使用正常加载器。") + "\n" + extra +
                (modpack.Count > 0 ? "\n整合包：将恢复本地导入、拖入和在线安装入口。" : "\n整合包：未发现已知安装限制。");
            return result;
        }
    }
    public static void Patch(string input, string output)
    {
        input = Path.GetFullPath(input); output = Path.GetFullPath(output);
        if (String.Equals(input, output, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("请另存为副本，不能覆盖原启动器。");
        LibraryBootstrap.Install();
        byte[] bytes = Read(input);
        AnalysisResult plan = AnalyzeBytes(bytes);
        if (plan.ChangeCount == 0) throw new InvalidOperationException("下载与整合包入口无需处理，未生成重复副本。");
        foreach (ByteChange change in plan.Changes)
        {
            for (int n = 0; n < change.Before.Length; n++)
                if (bytes[change.Offset + n] != change.Before[n]) throw Unsupported("指令校验失败");
            Array.Copy(change.After, 0, bytes, change.Offset, change.After.Length);
        }
        if (plan.ModpackRebuild) bytes = ModpackRepair.Repair(bytes);
        if (AnalyzeBytes(bytes).ChangeCount != 0) throw Unsupported("输出结构复检未通过");
        string expected = Hash(bytes);
        bool created = false, complete = false;
        try
        {
            using (FileStream stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true; stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
            }
            byte[] saved = Read(output);
            if (Hash(saved) != expected || AnalyzeBytes(saved).ChangeCount != 0) throw new IOException("写入后的校验失败。");
            complete = true;
        }
        finally { if (created && !complete) File.Delete(output); }
    }
}
