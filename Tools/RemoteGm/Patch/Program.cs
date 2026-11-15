// 定级：一级（GM发放参数合同）；仅固定原件生成独立候选，完整原流程保留。
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using System.Security.Cryptography;
using System.Text.Json;
using var module=ModuleDefMD.Load(args[0]);
if(args.Length==2&&args[1]=="--sqlite-audit")
{
 var rows=module.GetTypes().SelectMany(t=>t.Methods).Where(m=>m.HasBody).Select(m=>new{method=m.FullName,calls=m.Body.Instructions.Where(i=>i.Operand is IMethod r&&(r.DeclaringType.FullName.StartsWith("Microsoft.Data.Sqlite",StringComparison.Ordinal)||r.DeclaringType.Name.String.Contains("Sqlite"))).Select(i=>i.Operand.ToString()).Distinct().ToArray(),sql=m.Body.Instructions.Where(i=>i.OpCode==OpCodes.Ldstr&&((string)i.Operand).Contains("SELECT",StringComparison.OrdinalIgnoreCase)||i.OpCode==OpCodes.Ldstr&&((string)i.Operand).Contains("UPDATE ",StringComparison.OrdinalIgnoreCase)||i.OpCode==OpCodes.Ldstr&&((string)i.Operand).Contains("INSERT ",StringComparison.OrdinalIgnoreCase)||i.OpCode==OpCodes.Ldstr&&((string)i.Operand).Contains("DELETE ",StringComparison.OrdinalIgnoreCase)).Select(i=>(string)i.Operand).ToArray()}).Where(r=>r.calls.Length>0||r.sql.Length>0).ToArray();Console.WriteLine(JsonSerializer.Serialize(rows,new JsonSerializerOptions{WriteIndented=true}));return;
}
if(args.Length==3)
{
 if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[0]))).ToLowerInvariant()!="1abe0eba06eaa01d2de6b5b1e1480cf309a21bcfaca582d4251723a639a81974")throw new InvalidDataException("Original input mismatch");
 var item=module.GetTypes().Single(t=>t.FullName=="GmTool95CN.S5A9.V3GrantItem");
 var field=new FieldDefUser("<AmplifyValue>k__BackingField",new FieldSig(module.CorLibTypes.Int32),FieldAttributes.Private);item.Fields.Add(field);
 var get=new MethodDefUser("get_AmplifyValue",MethodSig.CreateInstance(module.CorLibTypes.Int32),MethodImplAttributes.IL|MethodImplAttributes.Managed,MethodAttributes.Public|MethodAttributes.SpecialName|MethodAttributes.HideBySig){Body=new CilBody()};
 get.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));get.Body.Instructions.Add(Instruction.Create(OpCodes.Ldfld,field));get.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));item.Methods.Add(get);
 var set=new MethodDefUser("set_AmplifyValue",MethodSig.CreateInstance(module.CorLibTypes.Void,module.CorLibTypes.Int32),MethodImplAttributes.IL|MethodImplAttributes.Managed,MethodAttributes.Public|MethodAttributes.SpecialName|MethodAttributes.HideBySig){Body=new CilBody()};
 foreach(var ins in new[]{Instruction.Create(OpCodes.Ldarg_0),Instruction.Create(OpCodes.Ldarg_1),Instruction.Create(OpCodes.Stfld,field),Instruction.Create(OpCodes.Ret)})set.Body.Instructions.Add(ins);item.Methods.Add(set);
 item.Properties.Add(new PropertyDefUser("AmplifyValue",PropertySig.CreateInstance(module.CorLibTypes.Int32)){GetMethod=get,SetMethod=set});
 var method=module.GetTypes().SelectMany(t=>t.Methods).Single(m=>m.HasBody&&m.MethodSig.Params.Count==1&&m.MethodSig.Params[0].FullName=="GmTool95CN.S5A9.V3GrantRequest"&&m.Body.Instructions.Any(i=>i.OpCode==OpCodes.Ldstr&&(string)i.Operand=="amp:"));
 method.Body.SimplifyBranches();var il=method.Body.Instructions;int start=il.Select((x,i)=>(x,i)).Single(p=>p.x.OpCode==OpCodes.Ldstr&&(string)p.x.Operand=="amp:").i;
 if(il[start+10].OpCode!=OpCodes.Ldloca_S&&il[start+10].OpCode!=OpCodes.Ldloca)throw new InvalidDataException("Unexpected amplifier value IL");
 if(il[start+1].Operand is not Local itemLocal)throw new InvalidDataException("Unexpected item local");
 var baseValue=new Local(module.CorLibTypes.Int32);method.Body.Variables.Add(baseValue);
 var target=il[start+10];target.OpCode=OpCodes.Ldloc;target.Operand=itemLocal;
 il.Insert(start+11,Instruction.Create(OpCodes.Callvirt,get));il.Insert(start+12,Instruction.Create(OpCodes.Stloc,baseValue));il.Insert(start+13,Instruction.Create(OpCodes.Ldloca,baseValue));method.Body.OptimizeBranches();
 // 已发现原SQL旁路：原GM只读页继续读，真实写入必须迁入游戏owner，不能另起SQLite writer。
 using(var sqlite=ModuleDefMD.Load(Path.Combine(Path.GetDirectoryName(args[0])!,"Microsoft.Data.Sqlite.dll")))
 {
  int readOnly=Convert.ToInt32(sqlite.GetTypes().Single(t=>t.FullName=="Microsoft.Data.Sqlite.SqliteOpenMode").Fields.Single(f=>f.Name=="ReadOnly").Constant.Value);
  var open=module.GetTypes().Single(t=>t.FullName=="GmTool95CN.S5A9.S5A9Sqlite").Methods.Single(m=>m.Name=="Open");var ops=open.Body.Instructions;
  int index=ops.Select((v,i)=>(v,i)).Single(p=>p.v.Operand is IMethod c&&c.FullName=="System.Void Microsoft.Data.Sqlite.SqliteConnectionStringBuilder::set_Mode(Microsoft.Data.Sqlite.SqliteOpenMode)").i;
  if(!ops[index-1].IsLdcI4())throw new InvalidDataException("Unexpected SQLite mode contract");ops[index-1].OpCode=OpCodes.Ldc_I4;ops[index-1].Operand=readOnly;
 }
 Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);module.Write(args[1]);
 using var original=ModuleDefMD.Load(args[0]);using var candidate=ModuleDefMD.Load(args[1]);
 var existing=original.GetTypes().SelectMany(t=>t.Methods).Where(m=>m.HasBody).ToDictionary(m=>m.FullName);
 var actual=candidate.GetTypes().SelectMany(t=>t.Methods).Where(m=>m.HasBody).ToDictionary(m=>m.FullName);
 string Body(MethodDef m)=>string.Join("\n",m.Body.Instructions.Select(i=>i.ToString()));
 var changed=existing.Where(p=>!actual.ContainsKey(p.Key)||Body(p.Value)!=Body(actual[p.Key])).Select(p=>p.Key).ToArray();
 if(changed.Length!=2||!changed.Contains(method.FullName)||!changed.Any(n=>n.Contains("S5A9Sqlite::Open(")))throw new InvalidDataException("Unexpected method changes");
 File.WriteAllText(args[2],JsonSerializer.Serialize(new{original_sha256="1abe0eba06eaa01d2de6b5b1e1480cf309a21bcfaca582d4251723a639a81974",patched_sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(args[1]))).ToLowerInvariant(),modified_method=method.FullName,added_property="V3GrantItem.AmplifyValue:int",original_method_count=existing.Count,unchanged_original_methods=existing.Count-2,changed_original_methods=changed,change="amp基础值不再取Upgrade；S5A9Sqlite.Open固定只读。其余原方法保留；直接SQL写待迁入游戏owner"},new JsonSerializerOptions{WriteIndented=true}));return;
}
foreach(var method in module.GetTypes().SelectMany(t=>t.Methods).Where(m=>m.HasBody))
{
 var il=method.Body.Instructions;var hits=il.Select((v,i)=>(v,i)).Where(x=>x.v.OpCode==OpCodes.Ldstr&&(string)x.v.Operand=="amp:").ToArray();
 foreach(var hit in hits){Console.WriteLine(method.FullName);for(int i=Math.Max(0,hit.i-16);i<Math.Min(il.Count,hit.i+30);i++)Console.WriteLine(i+" "+il[i]);}
}
