function Conn($store,[string]$user,[string]$password){
        $cs=[System.Data.Common.DbConnectionStringBuilder]::new()
        $cs['Server']=[string]$store.Host; $cs['Port']=[int]$store.Port
        $cs['Database']=[string]$store.Database; $cs['User ID']=$user
        $cs['Password']=$password; $cs['SslMode']='Required'
        return $cs.ConnectionString
    }
