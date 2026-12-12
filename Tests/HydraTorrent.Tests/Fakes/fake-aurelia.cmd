@echo off
rem Stand-in for aurelia.exe in tests. Called as: fake-aurelia.cmd --json <command> [args]
rem Emits the same JSON shapes Aurelia 0.5.8 does: results on stdout, progress NDJSON on stderr.
setlocal
set CMD=%2

if "%CMD%"=="install" goto install
if "%CMD%"=="available" goto available
if "%CMD%"=="list" goto list
if "%CMD%"=="login" goto login
if "%CMD%"=="play" goto play
if "%CMD%"=="uninstall" goto ok
if "%CMD%"=="update" goto doinstall
if "%CMD%"=="verify" goto doinstall
if "%CMD%"=="echoenv" goto echoenv
if "%CMD%"=="echoargs" goto echoargs
echo {"error":"unknown command","type":"invalid_input"}
exit /b 1

:install
if "%3"=="pause" goto pause
if "%3"=="stop" goto ok
if "%3"=="forget" goto ok
if "%3"=="resume" goto doinstall
if "%3"=="77" goto authfail
if "%3"=="99" goto slow
goto doinstall

:doinstall
echo {"event":"progress","state":"downloading","bytes_downloaded":40,"reused_bytes":0,"fetch_bytes":100,"total_bytes":100,"percent":40.0,"depot_id":1,"depot_bytes_downloaded":40,"depot_total_bytes":100,"depot_percent":40.0,"speed_bps":20,"eta_seconds":3,"file":"game.bin"} 1>&2
echo {"event":"progress","state":"verifying","bytes_downloaded":100,"reused_bytes":0,"fetch_bytes":100,"total_bytes":100,"percent":100.0,"depot_id":1,"depot_bytes_downloaded":100,"depot_total_bytes":100,"depot_percent":100.0,"speed_bps":0,"eta_seconds":null,"file":null} 1>&2
echo {"event":"result","schema":1,"ok":true}
exit /b 0

:slow
rem A long install that only ends when paused/killed.
echo {"event":"progress","state":"downloading","bytes_downloaded":10,"reused_bytes":0,"fetch_bytes":100,"total_bytes":100,"percent":10.0,"speed_bps":5,"eta_seconds":18,"file":"big.bin"} 1>&2
ping -n 30 127.0.0.1 >nul
exit /b 0

:pause
echo {"event":"pausing","app_id":%4}
exit /b 0

:authfail
echo {"error":"not logged in — run `aurelia login` first","hint":"run `aurelia login`","type":"auth_required"}
exit /b 77

:available
echo {"app_id":%3,"available":true,"install_path":"C:\\Games\\steamapps\\common\\Fake %3","pinned":false,"pinned_manifests":{}}
exit /b 0

:list
echo [{"app_id":570,"name":"Dota 2","is_installed":true,"install_path":"C:\\Games\\dota","is_owned":true,"assets":{"header":"https://example.invalid/570.jpg"},"type":"game"},{"app_id":440,"name":"Team Fortress 2","is_installed":false,"install_path":null,"is_owned":true,"type":"game"}]
exit /b 0

:login
if "%3"=="--health" goto health
rem Password login: ask for an e-mail code, read it from stdin, report the account it "signed in".
echo {"event":"awaiting_confirmation","message":"waiting"}
echo {"event":"guard_required","type":"email"}
set /p CODE=
if "%CODE%"=="cancel" goto cancelled
echo {"logged_in":true,"account":"%AURELIA_PASSWORD%-%CODE%"}
exit /b 0

:health
echo {"account":"tester","daemon":false,"logged_in":true,"steam_id":"76561190000000000","web_token":false}
exit /b 0

:cancelled
echo {"event":"result","schema":1,"ok":false,"type":"cancelled","error":"cancelled"}
exit /b 83

:play
ping -n 2 127.0.0.1 >nul
echo {"app_id":%3,"name":"Fake","status":"finished"}
exit /b 0

:echoenv
echo {"event":"env","password":"%AURELIA_PASSWORD%","config":"%AURELIA_CONFIG_DIR%"}
exit /b 0

:echoargs
echo {"event":"args","count":"%*"}
exit /b 0

:ok
echo {"ok":true}
exit /b 0
