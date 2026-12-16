using System.Runtime.InteropServices;
unsafe static class X{
 [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] static extern nint LoadLibraryExW(string p,nint f,uint fl);
 [DllImport("kernel32")] static extern nint GetProcAddress(nint m,[MarshalAs(UnmanagedType.LPStr)]string n);
 static nint M; static nint P(string n){var p=GetProcAddress(M,n); if(p==0) throw new Exception("no "+n); return p;}
 static string S(nint p)=>Marshal.PtrToStringUTF8(p)??"?";
 static void Main(string[] a){
  var g=a[0]; M=LoadLibraryExW(g+"\\GameAssembly.dll",0,8); Console.WriteLine($"module {M:X} err {Marshal.GetLastWin32Error()}"); if(M==0) return;
  ((delegate* unmanaged<nint,void>)P("il2cpp_set_data_dir"))(Marshal.StringToCoTaskMemUTF8(g+"\\Quadrillion_Carrots_Data\\il2cpp_data"));
  Console.WriteLine("init"); Console.Out.Flush();
  int rc=((delegate* unmanaged<nint,int>)P("il2cpp_init"))(Marshal.StringToCoTaskMemUTF8("classlist")); Console.WriteLine("init rc "+rc); Console.Out.Flush();
  nuint c; var dom=((delegate* unmanaged<nint>)P("il2cpp_domain_get"))(); var asms=((delegate* unmanaged<nint,nuint*,nint*>)P("il2cpp_domain_get_assemblies"))(dom,&c); Console.WriteLine("assemblies "+c);
  var img=(delegate* unmanaged<nint,nint>)P("il2cpp_assembly_get_image"); var iname=(delegate* unmanaged<nint,nint>)P("il2cpp_image_get_name");
  var cc=(delegate* unmanaged<nint,nuint>)P("il2cpp_image_get_class_count"); var gc=(delegate* unmanaged<nint,nuint,nint>)P("il2cpp_image_get_class");
  var cn=(delegate* unmanaged<nint,nint>)P("il2cpp_class_get_name"); var cns=(delegate* unmanaged<nint,nint>)P("il2cpp_class_get_namespace"); var par=(delegate* unmanaged<nint,nint>)P("il2cpp_class_get_parent"); var decl=(delegate* unmanaged<nint,nint>)P("il2cpp_class_get_declaring_type");
  var gf=(delegate* unmanaged<nint,nint*,nint>)P("il2cpp_class_get_fields"); var fn=(delegate* unmanaged<nint,nint>)P("il2cpp_field_get_name"); var ft=(delegate* unmanaged<nint,nint>)P("il2cpp_field_get_type"); var tn=(delegate* unmanaged<nint,nint>)P("il2cpp_type_get_name");
  var gm=(delegate* unmanaged<nint,nint*,nint>)P("il2cpp_class_get_methods"); var mn=(delegate* unmanaged<nint,nint>)P("il2cpp_method_get_name"); var pc=(delegate* unmanaged<nint,uint>)P("il2cpp_method_get_param_count"); var mp=(delegate* unmanaged<nint,uint,nint>)P("il2cpp_method_get_param"); var rt=(delegate* unmanaged<nint,nint>)P("il2cpp_method_get_return_type");
  string N(nint k){var d=decl(k); if(d!=0) return N(d)+"/"+S(cn(k)); var ns=S(cns(k)); return ns==""?S(cn(k)):ns+"."+S(cn(k));}
  using var w=new StreamWriter(a[1]);
  for(nuint i=0;i<c;i++){var im=img(asms[i]); if(!S(iname(im)).StartsWith("Assembly-CSharp.")) continue;
   for(nuint j=0;j<cc(im);j++){var k=gc(im,j); var u=par(k); w.WriteLine($"class Assembly-CSharp|{N(k)} : {(u==0?"":S(cn(u)))}"); nint it=0,x;
    while((x=gf(k,&it))!=0) w.WriteLine($"  field {S(tn(ft(x)))} {S(fn(x))}"); it=0;
    while((x=gm(k,&it))!=0){var ps=new string[pc(x)]; for(uint q=0;q<ps.Length;q++) ps[q]=S(tn(mp(x,q))); w.WriteLine($"  method {S(tn(rt(x)))} {S(mn(x))}({string.Join(", ",ps)})");}
   }}
  w.Flush(); Console.WriteLine("done"); Console.Out.Flush(); Environment.Exit(0);
 }}
