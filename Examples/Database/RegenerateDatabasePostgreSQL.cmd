@echo off

setlocal

set "TOOL_DIR=..\..\Bin\net48"
set "NPGSQL_DIR=..\..\Libs\Npgsql\net48"

if not exist "%TOOL_DIR%\DatabaseRegenerator.exe" (
  echo DatabaseRegenerator.exe was not found in %TOOL_DIR%.
  exit /b 1
)

if not exist "%NPGSQL_DIR%\Npgsql.dll" (
  echo Npgsql.dll was not found in %NPGSQL_DIR%.
  exit /b 1
)

copy /Y "%NPGSQL_DIR%\*.dll" "%TOOL_DIR%\" >nul || exit /b 1

set /p "pass=PostgreSQL password: "
"%TOOL_DIR%\DatabaseRegenerator.exe" /loadtyperef:CommonSchema /loadtype:MailSchema /connect:"Host=localhost;Username=postgres;Password=%pass%;Database=postgres" /database:Mail /regenpgsql:MailData || exit /b 1
"%TOOL_DIR%\DatabaseRegenerator.exe" /loadtyperef:CommonSchema /loadtype:TestSchema /connect:"Host=localhost;Username=postgres;Password=%pass%;Database=postgres" /database:Test /regenpgsql:TestData || exit /b 1
