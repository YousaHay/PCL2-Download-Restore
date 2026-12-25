using System;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
class MakeAdaptiveFixtures
{
 static void Main(string[] args)
 {
  Directory.CreateDirectory(args[1]);
  using (var m=ModuleDefMD.Load(args[0]))
  {
   m.Assembly.Version=new Version(9,8,7,6);
   m.Assembly.Name="PCL Custom Build";
   m.GlobalType.Fields.Add(new FieldDefUser("FixturePadding", new FieldSig(m.CorLibTypes.Int32), FieldAttributes.Public|FieldAttributes.Static));
   var init=m.Find("PCL.PageDownloadInstall",false).Methods.Single(x=>x.Name=="LoaderInit");
   for(int n=0;n<7;n++)init.Body.Instructions.Insert(0,Instruction.Create(OpCodes.Nop));
   var modify=m.Find("PCL.PageDownloadModify",false).Methods.Single(x=>x.Name=="LoadInstanceFinished");
   var mi=modify.Body.Instructions;
   var card=mi.Single(i=>i.OpCode==OpCodes.Callvirt && ((IMethod)i.Operand).Name=="get_CardMinecraft");
   var constant=mi[mi.IndexOf(card)+1]; constant.OpCode=OpCodes.Ldc_I4;constant.Operand=2;
   m.Write(Path.Combine(args[1],"shifted-layout.exe"));
  }
  using (var m=ModuleDefMD.Load(args[0]))
  {
   var init=m.Find("PCL.PageDownloadInstall",false).Methods.Single(x=>x.Name=="LoaderInit");
   var body=init.Body.Instructions;
   var gate=body.Single(i=>i.OpCode==OpCodes.Call&&((IMethod)i.Operand).Name=="get_HasDeveloperKey");
   // Two switchable gates in one entry point are ambiguous for the modern byte patch.
   body.Insert(body.IndexOf(gate)+1,Instruction.Create(OpCodes.Call,(IMethod)gate.Operand));
   init.Body.KeepOldMaxStack=true;
   m.Write(Path.Combine(args[1],"multiple-gates.exe"));
  }
  using (var m=ModuleDefMD.Load(args[0]))
  {
   var entry=m.Find("PCL.ModModpack",false).Methods.Single(x=>x.Name=="ModpackInstall"&&x.Parameters.Count==0);
   var gate=entry.Body.Instructions.Single(i=>i.OpCode==OpCodes.Call&&((IMethod)i.Operand).Name=="get_HasDeveloperKey");
   // A required modpack gate that is no longer recognizable as a switchable key call.
   gate.OpCode=OpCodes.Ldc_I4_0;gate.Operand=null;
   entry.Body.KeepOldMaxStack=true;
   m.Write(Path.Combine(args[1],"missing-required-gate.exe"));
  }
  using (var m=ModuleDefMD.Load(args[2]))
  {
   m.Assembly.Version=new Version(2,14,0,0);
   m.Write(Path.Combine(args[1],"already-normal.exe"));
  }
  byte[] original=File.ReadAllBytes(args[0]);
  byte[] appended=new byte[original.Length+4096];Array.Copy(original,appended,original.Length);
  for(int n=original.Length;n<appended.Length;n++)appended[n]=(byte)(n%251);
  File.WriteAllBytes(Path.Combine(args[1],"different-size-and-hash.exe"),appended);
  original[0x30]^=1;
  File.WriteAllBytes(Path.Combine(args[1],"different-hash.exe"),original);
 }
}
