using System.IO;
using System.Text.Json;
using ZapretUI.Services;

internal static class RouteChecks
{
    public static void Run(Action<bool,string> check)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        string own = "http://127.0.0.1:52341/zapretui-" + new string('a',32) + ".pac";
        string other = "http://127.0.0.1:52341/another.pac";
        (int Flags, string Url) state = (5,own);
        bool busy = false;
        int writes = 0;
        void Set(int flags,string url) { writes++; state=(flags,url); }
        bool RunRecovery() => AiRouting.RecoverState(path,()=>state,Set,port=>{
            check(port==52341,"PAC port");
            return busy;
        });
        try
        {
            check(RunRecovery() && state==(1,""),"orphan without backup");
            check(!RunRecovery() && writes==1,"idempotent recovery");
            foreach(var url in new[]{other,own+"?x",own+"\n",own.Replace("52341","65536"),
                own.Replace("127.0.0.1","example.com"),own.Replace("http:","https:"),""})
            {
                state=(5,url);
                check(!RunRecovery() && state==(5,url) && writes==1,"foreign PAC untouched");
            }
            state=(5,own);
            busy=true;
            try { RunRecovery(); check(false,"must keep live proxy"); }
            catch(AiServices.ConfigError){check(writes==1 && state==(5,own),"live proxy preserved");}
            busy=false;
            state=(15,own);
            check(RunRecovery() && state==(11,""),"manual and autodetect preserved");
            File.WriteAllText(path,"{");
            state=(5,own);
            check(RunRecovery() && state==(1,""),"incomplete backup");
            File.WriteAllText(path,JsonSerializer.Serialize(new {Url=own,Flags=9,InactiveUrl=other}));
            state=(5,own);
            check(RunRecovery() && state==(9,other) && !File.Exists(path),"restore prior inactive URL");
            File.WriteAllText(path,JsonSerializer.Serialize(new {Url=own.Replace("52341","55555"),Previous=own,Flags=9}));
            state=(5,own);
            check(RunRecovery() && state==(9,""),"interrupted route replacement");
            File.WriteAllText(path,JsonSerializer.Serialize(new {Url=own,Flags=9}));
            state=(5,other);
            check(!RunRecovery() && state==(5,other),"foreign replacement");
            state=(5,own);
            int prior=writes;
            try {AiRouting.RecoverState(path,()=>state,Set,_=>{state=(5,other);return false;});check(false,"race");}
            catch(AiServices.ConfigError){check(prior==writes && state==(5,other),"changed during inspection");}
            File.WriteAllText(path,JsonSerializer.Serialize(new {Url=own,Flags=9}));
            state=(5,own);
            try {AiRouting.RecoverState(path,()=>state,(_,_)=>{},_=>false);check(false,"ignored write");}
            catch(IOException){check(File.Exists(path),"retain backup after failure");}
        }
        finally { File.Delete(path); }
    }
}
