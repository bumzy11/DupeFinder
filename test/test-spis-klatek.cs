using System;using System.Collections.Generic;using System.Diagnostics;using System.IO;using System.Linq;using System.Security.Cryptography;using System.Text;
public static class P {
  class F { public string Path; public long Size, Mod; public string Key; }
  class R { public string Spots="", Index=""; public int IndexLen, Reads; public bool Var, Mp4; public double Ms; public string Err; }
  const int B=65536;
  static int Fill(Stream s,byte[] b,int n){int k=0,r;while(k<n&&(r=s.Read(b,k,n-k))>0)k+=r;return k;}
  static string Hex(byte[] b){return BitConverter.ToString(b).Replace("-","").Substring(0,24);}
  static long U32(byte[] b,int i){return (long)b[i]<<24|(long)b[i+1]<<16|(long)b[i+2]<<8|b[i+3];}
  static bool Variable(byte[] m,int len){ // czy jakikolwiek stsz/stz2 ma osobny rozmiar kazdej klatki
    for(int i=4;i+16<len;i++) if(m[i]=='s'&&m[i+1]=='t'&&m[i+2]=='s'&&m[i+3]=='z'&&U32(m,i+8)==0&&U32(m,i+12)>1) return true; return false; }
  static R Read(string path,long size){
    var r=new R();var w=Stopwatch.StartNew();
    try{ if(((int)File.GetAttributes(path)&(0x1000|0x40000|0x400000))!=0) throw new IOException("cloud");
      using(var s=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,1,FileOptions.RandomAccess)) using(var h=SHA256.Create()){
        if(s.Length!=size) throw new IOException("size");
        var buf=new byte[B]; long[] at={(long)((size-B)*0.05),(size-B)/2,size-B};
        var head=new byte[B]; int hn=Fill(s,head,B); r.Reads++;
        long pos=0; var b=new byte[16]; long moov=-1,mlen=0;
        for(int hop=0;hop<12&&pos+16<=size;hop++){
          if(pos+16<=hn) Buffer.BlockCopy(head,(int)pos,b,0,16); else { s.Position=pos; if(Fill(s,b,16)<16)break; r.Reads++; }
          string t=Encoding.ASCII.GetString(b,4,4); long n=U32(b,0);
          if(pos==0&&t!="ftyp"&&t!="wide"&&t!="moov"&&t!="mdat"&&t!="free"&&t!="skip")break; r.Mp4=true;
          if(n==1)n=U32(b,8)<<32|U32(b,12); if(n==0)n=size-pos; if(n<8||n>size-pos)break;
          if(t=="moov"){moov=pos;mlen=Math.Min(n,16<<20);break;} pos+=n; }
        foreach(var a in at){ s.Position=a; Fill(s,buf,B); r.Reads++; h.TransformBlock(buf,0,B,null,0);} h.TransformFinalBlock(buf,0,0); r.Spots=Hex(h.Hash);
        if(moov>=0){ var m=new byte[mlen]; s.Position=moov; int k=Fill(s,m,m.Length); r.Reads++; r.IndexLen=k; r.Var=Variable(m,k); using(var g=SHA256.Create()) r.Index=Hex(g.ComputeHash(m,0,k)); }
      } }catch(Exception e){ r.Err=e.GetType().Name; }
    r.Ms=w.Elapsed.TotalMilliseconds; return r; }
  static string[] Lines(string f){using(var s=new FileStream(f,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))using(var t=new StreamReader(s,Encoding.UTF8))return t.ReadToEnd().Split('\n');}
  static double Med(List<double> x){x.Sort();return x.Count==0?0:x[x.Count/2];}
  public static string Run(string dir,int maxSeconds){
    var o=new StringBuilder(); var total=Stopwatch.StartNew(); var rnd=new Random(7);
    var groups=new List<List<F>>(); List<F> cur=null;
    foreach(var l in Lines(Path.Combine(dir,"lista-v1.txt"))){var p=l.TrimEnd('\r').Split('\t'); if(p[0]=="G"){cur=new List<F>();groups.Add(cur);} else if(p[0]=="F"&&p.Length>=9&&cur!=null)cur.Add(new F{Path=p[8],Size=long.Parse(p[2]),Mod=long.Parse(p[3]),Key=p[6]+p[7]});}
    var ok=groups.Where(g=>g.Count>1&&g[0].Size>1000000&&g[0].Key!=""&&g[1].Key==g[0].Key).OrderBy(g=>rnd.Next()).ToList();
    Func<List<F>,bool> onM=g=>g[0].Path[0]=='M'&&g[1].Path[0]=='M'; Func<List<F>,bool> same=g=>Math.Abs(g[0].Mod-g[1].Mod)<=20000000;
    var sets=new List<KeyValuePair<string,List<F[]>>>();
    sets.Add(new KeyValuePair<string,List<F[]>>("ZGODNE M+M",ok.Where(onM).Where(same).Take(120).Select(g=>new[]{g[0],g[1]}).ToList()));
    sets.Add(new KeyValuePair<string,List<F[]>>("ZGODNE inne dyski",ok.Where(g=>!onM(g)&&same(g)).Take(100).Select(g=>new[]{g[0],g[1]}).ToList()));
    sets.Add(new KeyValuePair<string,List<F[]>>("ZGODNE rozne daty",ok.Where(g=>!same(g)).Take(60).Select(g=>new[]{g[0],g[1]}).ToList()));
    // rozne: z zapamietanych wynikow; ten sam rodzaj i rozmiar, inny hash
    var known=new Dictionary<string,F>();
    foreach(var l in Lines(Path.Combine(dir,"hashe-v1.txt"))){int t=l.IndexOf('\t');if(t!=64)continue;var p=l.Substring(65).Split('|');if(p.Length!=7||(p[0]!="L"&&p[0]!="S"))continue;
      known[p[0]+p[5]]=new F{Path=p[5],Size=long.Parse(p[2]),Mod=long.Parse(p[3]),Key=p[0]+l.Substring(0,64)};}
    var bySize=known.Values.Where(f=>f.Size>1000000).GroupBy(f=>f.Key[0]+"|"+f.Size).ToList();
    var n1=new List<F[]>();var n2=new List<F[]>();
    foreach(var g in bySize){var a=g.ToList();for(int i=0;i<a.Count;i++)for(int j=i+1;j<a.Count&&j<i+4;j++)if(a[i].Key!=a[j].Key&&a[i].Path!=a[j].Path){(Path.GetFileName(a[i].Path)==Path.GetFileName(a[j].Path)?n1:n2).Add(new[]{a[i],a[j]});}}
    o.AppendLine("znane rozne pary: ta sama nazwa "+n1.Count+", inna nazwa "+n2.Count);
    sets.Add(new KeyValuePair<string,List<F[]>>("ROZNE ta sama nazwa i rozmiar",n1.OrderBy(x=>rnd.Next()).Take(150).ToList()));
    sets.Add(new KeyValuePair<string,List<F[]>>("ROZNE ten sam rozmiar, inna nazwa",n2.OrderBy(x=>rnd.Next()).Take(150).ToList()));
    foreach(var set in sets){ int n=0,err=0,sp=0,ix=0,both=0,onlyIx=0,onlySp=0,none=0,mp4=0,var=0,noneNoIx=0;long len=0;double reads=0;var ms=new List<double>();var perFile=new List<double>();var exts=new Dictionary<string,int>();
      foreach(var p in set.Value){ if(total.Elapsed.TotalSeconds>maxSeconds)break; var a=Read(p[0].Path,p[0].Size);var b=Read(p[1].Path,p[1].Size);
        if(a.Err!=null||b.Err!=null){err++;continue;} n++; bool ds=a.Spots!=b.Spots,di=a.Index!=b.Index; if(ds)sp++; if(di)ix++; if(ds&&di)both++; if(di&&!ds)onlyIx++; if(ds&&!di)onlySp++; if(!ds&&!di){none++; if(a.IndexLen==0)noneNoIx++;}
        if(a.IndexLen>0){mp4++;len+=a.IndexLen;} if(a.Var)var++; reads+=a.Reads+b.Reads; ms.Add(a.Ms+b.Ms);perFile.Add(a.Ms);perFile.Add(b.Ms);
        var e=Path.GetExtension(p[0].Path).ToLower();int c;exts.TryGetValue(e,out c);exts[e]=c+1; }
      double avg=ms.Count==0?0:ms.Average(),med=Med(ms); double p95=ms.Count==0?0:ms[(int)(ms.Count*0.95)];
      o.AppendLine(set.Key+": par "+n+", bledy "+err+" | rozne w 3 miejscach "+sp+", rozny spis "+ix+", oba "+both+", TYLKO spis "+onlyIx+", TYLKO miejsca "+onlySp+", NIC nie wykazalo "+none+" (bez spisu "+noneNoIx+") | ze spisem "+mp4+", spis ze zmiennym rozmiarem klatek "+var+", sr. spis KB "+(mp4==0?0:len/mp4/1024)+" | odczytow na plik "+(n==0?0:reads/n/2).ToString("0.0")+" | ms na pare: srednio "+avg.ToString("0")+", mediana "+med.ToString("0")+", p95 "+p95.ToString("0")+" | "+string.Join(" ",exts.Select(x=>x.Key+"="+x.Value)));
    }
    o.AppendLine("razem s: "+total.Elapsed.TotalSeconds.ToString("0")); return o.ToString(); }
}
