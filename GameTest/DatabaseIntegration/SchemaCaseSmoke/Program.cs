using Core.Data;
foreach(int mode in new[]{0,1,2}) {
    if(!MySqlSchemaCase.Matches("GlobalDB","GlobalDB",mode))throw new Exception("exact");
    if(MySqlSchemaCase.Matches("globaldb","GlobalDB",mode)!=(mode!=0))throw new Exception("case");
    if(MySqlSchemaCase.Matches("GameDB02","GameDB01",mode))throw new Exception("wrong world");
    if(MySqlSchemaCase.Matches(null,"GlobalDB",mode))throw new Exception("null");
}
try { MySqlSchemaCase.Matches("GlobalDB","GlobalDB",3); throw new Exception("unknown mode accepted"); } catch(System.IO.InvalidDataException) {}
Console.WriteLine("PASS schema case policy");
