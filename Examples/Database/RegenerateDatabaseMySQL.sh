if [ ! -f ../../Bin/net48/MySql.Data.dll ];
then
  echo No Bin/net48/MySql.Data.dll. Run Src\DownloadDatabasePackages.cmd and copy files in Libs/MySql.Data/net48 to Bin/net48. Copy temp.exe.config to DatabaseRegenerator.exe.config.
  exit
fi

echo Please input password:
read pass
mono ../../Bin/net48/DatabaseRegenerator.exe /loadtyperef:CommonSchema /loadtype:MailSchema "/connect:\"server=localhost;uid=root;pwd=${pass};\"" /database:Mail /regenmysql:MailData
mono ../../Bin/net48/DatabaseRegenerator.exe /loadtyperef:CommonSchema /loadtype:TestSchema "/connect:\"server=localhost;uid=root;pwd=${pass};\"" /database:Test /regenmysql:TestData
