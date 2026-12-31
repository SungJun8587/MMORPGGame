using Game.ZoneCommon;

internal static class RecoveryInventory
{
    internal static void Run(TopologyConfig cfg,Report r)
    {
        if (!string.IsNullOrWhiteSpace(cfg.ScopedRoot))
        {
            try
            {
                ScopedRecoveryPaths.VerifyDistinct(cfg.LegacyRoot,cfg.ScopedRoot);
                ScopedRecoveryPaths.VerifyScopedInventory(cfg.ScopedRoot);
                if (Directory.Exists(cfg.ScopedRoot))
                    r.Add("HF6","filesystem","full scoped inventory",true,"local observation only");
                else
                    r.Info("HF6","filesystem","full scoped inventory","configured root not present; no journal isolation verified");
            }
            catch(Exception ex) { r.Add("HF6","filesystem","full scoped inventory",false,ex.GetType().Name); }
        }
        else r.Info("HF6","filesystem","full scoped inventory","not configured; external fence unverified");
        foreach(var group in cfg.Groups)
        foreach(var c in group.Channels)
        {
            string gatewayScope=$"g{group.Id}/c{c.Id}/gw{c.Gateway}";
            if(string.IsNullOrWhiteSpace(cfg.ScopedRoot))
                r.Info("CFG32",gatewayScope,"Gateway journal reservation","not configured; write-behind not certified");
            else
            {
                try
                {
                    var target=new TopologyScope(group.Id,c.Id,c.Gateway).GatewayRecoveryDirectory(cfg.ScopedRoot);
                    ScopedRecoveryPaths.VerifyDistinct(cfg.LegacyRoot,target);
                    ScopedRecoveryPaths.VerifyGatewayReservation(target);
                    if(Directory.Exists(target))
                        r.Info("CFG32",gatewayScope,"Gateway journal reservation","empty local reservation; write-behind not certified");
                    else
                        r.Info("CFG32",gatewayScope,"Gateway journal reservation","directory not present; no isolation verified");
                }
                catch(Exception ex) { r.Add("CFG32",gatewayScope,"Gateway journal reservation",false,ex.GetType().Name); }
            }
            foreach(var zone in c.Zones)
            {
                string scope=$"g{group.Id}/c{c.Id}/z{zone}";
                try
                {
                    string legacy=Path.Combine(cfg.LegacyRoot,$"Zone-{zone}");
                    Inspect(legacy,r,scope,"legacy");
                    if(string.IsNullOrWhiteSpace(cfg.ScopedRoot))
                    {
                        r.Info("CFG14",scope,"scoped journal","not configured; no isolation certification");
                        continue;
                    }
                    var target=new TopologyScope(group.Id,c.Id,c.Gateway).ZoneRecoveryDirectory(cfg.ScopedRoot,(uint)zone);
                    ScopedRecoveryPaths.VerifyDistinct(cfg.LegacyRoot,target);
                    Inspect(target,r,scope,"scoped");
                }
                catch(Exception ex) { r.Add("CFG14",scope,"journal observation",false,ex.GetType().Name); }
            }
        }
        r.Info("CFG14","filesystem","coverage","local configured paths only; other hosts/working directories and Gateway journal require offline inventory");
    }
    private static void Inspect(string path,Report r,string scope,string label)
    {
        ScopedRecoveryPaths.VerifyNoAlias(path);
        if(!Directory.Exists(path)) { r.Info("CFG14",scope,label+" directory","not present; not verified empty"); return; }
        int pending=0,unknown=0,total=0;
        foreach(string file in Directory.EnumerateFileSystemEntries(path))
        {
            if(++total>20000) throw new InvalidDataException();
            var attr=File.GetAttributes(file);
            string name=Path.GetFileName(file), ext=Path.GetExtension(file);
            if((attr&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0) unknown++;
            else if(ext.Equals(".hold",StringComparison.OrdinalIgnoreCase)||ext.Equals(".tmp",StringComparison.OrdinalIgnoreCase)) pending++;
            else if(name!="recovery.lock"&&!ext.Equals(".resolved",StringComparison.OrdinalIgnoreCase)) unknown++;
        }
        r.Add("CFG14",scope,label+" evidence inventory",pending==0&&unknown==0,$"pending={pending}, unknown={unknown}; no replay performed");
        string lockPath=Path.Combine(path,"recovery.lock");
        if(File.Exists(lockPath))
        {
            try { using var f=new FileStream(lockPath,FileMode.Open,FileAccess.Read,FileShare.None); r.Info("CFG14",scope,label+" lock","exclusive read opened; momentary observation only"); }
            catch(IOException) { r.Add("CFG14",scope,label+" lock",false,"busy or unavailable"); }
        }
    }
}
