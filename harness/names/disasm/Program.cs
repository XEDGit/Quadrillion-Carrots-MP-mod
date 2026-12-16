using System.Runtime.InteropServices; using Iced.Intel;
unsafe static class X{
 [DllImport("kernel32",CharSet=CharSet.Unicode)] static extern nint LoadLibraryExW(string p,nint f,uint fl);
 [DllImport("kernel32")] static extern nint GetProcAddress(nint m,[MarshalAs(UnmanagedType.LPStr)]string n);
 static nint M; static nint P(string n)=>GetProcAddress(M,n); static string S(nint p)=>Marshal.PtrToStringUTF8(p)??"?"; static nint U(string s)=>Marshal.StringToCoTaskMemUTF8(s);
 static void Main(string[] a){ var g=a[0]; M=LoadLibraryExW(g+"\\GameAssembly.dll",0,8);
  ((delegate* unmanaged<nint,void>)P("il2cpp_set_data_dir"))(U(g+"\\Quadrillion_Carrots_Data\\il2cpp_data")); ((delegate* unmanaged<nint,int>)P("il2cpp_init"))(U("x"));
  nuint c; var asms=((delegate* unmanaged<nint,nuint*,nint*>)P("il2cpp_domain_get_assemblies"))(((delegate* unmanaged<nint>)P("il2cpp_domain_get"))(),&c);
  nint im=0; for(nuint i=0;i<c;i++){var x=((delegate* unmanaged<nint,nint>)P("il2cpp_assembly_get_image"))(asms[i]); if(S(((delegate* unmanaged<nint,nint>)P("il2cpp_image_get_name"))(x))=="Assembly-CSharp.dll") im=x;}
  var gm=(delegate* unmanaged<nint,nint*,nint>)P("il2cpp_class_get_methods"); var mn=(delegate* unmanaged<nint,nint>)P("il2cpp_method_get_name"); var gc=(delegate* unmanaged<nint,nuint,nint>)P("il2cpp_image_get_class"); var cc=(delegate* unmanaged<nint,nuint>)P("il2cpp_image_get_class_count"); var cn=(delegate* unmanaged<nint,nint>)P("il2cpp_class_get_name");
  var names=new SortedDictionary<long,string>(); var want=new List<(string,nint)>();
  for(nuint j=0;j<cc(im);j++){var k=gc(im,j); nint it=0,m; while((m=gm(k,&it))!=0){var p=*(nint*)m; var n=S(cn(k))+"."+S(mn(m)); if(p!=0) names[p]=n; if(a.Skip(1).Contains(n)) want.Add((n,p));}}
  foreach(var(n,p) in want){ Console.WriteLine("=== "+n); if(p==0) continue; long end=names.Keys.Where(x=>x>p).DefaultIfEmpty(p+400).First(); int len=(int)Math.Min(end-p,1400);
   var code=new byte[len]; Marshal.Copy(p,code,0,len); var d=Decoder.Create(64,code); d.IP=(ulong)p; var f=new IntelFormatter(); int cnt=0;
   while(d.IP<(ulong)(p+len)&&cnt++<170){var ins=d.Decode(); if(ins.Mnemonic==Mnemonic.Int3) break; var o=new StringOutput(); f.Format(ins,o); var t=o.ToStringAndReset(); if(ins.IsCallNear||ins.IsJmpNear||ins.IsJmpShort){ if(names.TryGetValue((long)ins.NearBranchTarget,out var q)) t+="   ; "+q; } Console.WriteLine("  "+t);} }
  foreach(var cl in new[]{"Field","Beacon"}){ var k=((delegate* unmanaged<nint,nint,nint,nint>)P("il2cpp_class_from_name"))(im,U("QuadrillionCarrots"),U(cl)); nint it=0,fl; while((fl=((delegate* unmanaged<nint,nint*,nint>)P("il2cpp_class_get_fields"))(k,&it))!=0) Console.Write($"{cl}+{((delegate* unmanaged<nint,nuint>)P("il2cpp_field_get_offset"))(fl):X}={S(((delegate* unmanaged<nint,nint>)P("il2cpp_field_get_name"))(fl))} "); Console.WriteLine();}
  Console.Out.Flush(); Environment.Exit(0);
 }}
