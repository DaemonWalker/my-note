@echo off
setlocal

set "ROOT=%~dp0"
set "PROJECT=%ROOT%src\MyNote\MyNote.csproj"
set "APP_DIR=%ROOT%src\MyNote\bin\Debug\net10.0\win-x64"
set "EXE=%APP_DIR%\MyNote.exe"
set "MODEL_LINK=%APP_DIR%\models"

where dotnet >nul 2>&1
if errorlevel 1 (
    if exist "%ProgramFiles%\dotnet\dotnet.exe" (
        set "PATH=%ProgramFiles%\dotnet;%PATH%"
    ) else (
        echo [ERROR] dotnet SDK not found in PATH.
        pause
        exit /b 1
    )
)

dotnet build "%PROJECT%" -c Debug
if errorlevel 1 (
    echo [ERROR] Debug build failed.
    pause
    exit /b 1
)

if not exist "%EXE%" (
    echo [ERROR] Not found: %EXE%
    pause
    exit /b 1
)

if exist "%ROOT%models\bge-small-zh-v1.5\model.onnx" (
    fsutil reparsepoint query "%MODEL_LINK%" >nul 2>&1
    if not errorlevel 1 (
        rmdir "%MODEL_LINK%"
    ) else (
        if exist "%MODEL_LINK%\" rmdir /S /Q "%MODEL_LINK%"
    )
    mklink /J "%MODEL_LINK%" "%ROOT%models" >nul
    if errorlevel 1 (
        echo [WARN] Failed to link %MODEL_LINK% to %ROOT%models.
    )
) else (
    echo [WARN] Local model not found at %ROOT%models. App will show model setup page.
)

start "" "%EXE%"
endlocal
