using System.Collections.Immutable; using System.Reflection.Metadata; using System.Reflection.PortableExecutable;
var pe=new PEReader(File.OpenRead(args[0])); var r=pe.GetMetadataReader(); var p=new P();
using var w=new StreamWriter(args[1]);
foreach(var h in r.TypeDefinitions){ var t=r.GetTypeDefinition(h);
 var b=t.BaseType.IsNil?"":t.BaseType.Kind==HandleKind.TypeDefinition?p.N(r,(TypeDefinitionHandle)t.BaseType):t.BaseType.Kind==HandleKind.TypeReference?p.GetTypeFromReference(r,(TypeReferenceHandle)t.BaseType,0):"?";
 w.WriteLine($"class Assembly-CSharp|{p.N(r,h)} : {b[(b.LastIndexOfAny(new[]{'.','/'})+1)..]}");
 foreach(var fh in t.GetFields()){var f=r.GetFieldDefinition(fh); w.WriteLine($"  field {f.DecodeSignature(p,null)} {r.GetString(f.Name)}");}
 foreach(var mh in t.GetMethods()){var m=r.GetMethodDefinition(mh); var s=m.DecodeSignature(p,null); w.WriteLine($"  method {s.ReturnType} {r.GetString(m.Name)}({string.Join(", ",s.ParameterTypes)})");}
}
class P:ISignatureTypeProvider<string,object>{
 public string N(MetadataReader r,TypeDefinitionHandle h){var t=r.GetTypeDefinition(h); var d=t.GetDeclaringType(); var n=r.GetString(t.Name); if(!d.IsNil) return N(r,d)+"/"+n; var ns=r.GetString(t.Namespace); return ns==""?n:ns+"."+n;}
 public string GetArrayType(string e,ArrayShape s)=>e+"["+new string(',',s.Rank-1)+"]"; public string GetByReferenceType(string e)=>e+"&"; public string GetFunctionPointerType(MethodSignature<string> s)=>"fnptr";
 public string GetGenericInstantiation(string g,ImmutableArray<string> a)=>System.Text.RegularExpressions.Regex.Replace(g,@"`\d+","")+"<"+string.Join(", ",a)+">";
 public string GetGenericMethodParameter(object c,int i)=>"T"; public string GetGenericTypeParameter(object c,int i)=>"T"; public string GetModifiedType(string m,string u,bool q)=>u; public string GetPinnedType(string e)=>e; public string GetPointerType(string e)=>e+"*";
 public string GetPrimitiveType(PrimitiveTypeCode t)=>"System."+t; public string GetSZArrayType(string e)=>e+"[]"; public string GetTypeFromDefinition(MetadataReader r,TypeDefinitionHandle h,byte k)=>N(r,h);
 public string GetTypeFromReference(MetadataReader r,TypeReferenceHandle h,byte k){var t=r.GetTypeReference(h); var n=r.GetString(t.Name); if(t.ResolutionScope.Kind==HandleKind.TypeReference) return GetTypeFromReference(r,(TypeReferenceHandle)t.ResolutionScope,0)+"/"+n; var ns=r.GetString(t.Namespace); return ns==""?n:ns+"."+n;}
 public string GetTypeFromSpecification(MetadataReader r,object c,TypeSpecificationHandle h,byte k)=>r.GetTypeSpecification(h).DecodeSignature(this,c);
}
