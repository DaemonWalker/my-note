@echo off
setlocal

set "ROOT=%~dp0"
set "APP_DIR=%ROOT%publish\MyNote"
set "EXE=%APP_DIR%\MyNote.exe"
set "MODEL_SRC=%ROOT%models\bge-small-zh-v1.5"
set "MODEL_DST_DIR=%APP_DIR%\models"
set "MODEL_DST=%MODEL_DST_DIR%\bge-small-zh-v1.5"

if not exist "%EXE%" (
    echo [ERROR] Not found: %EXE%
    echo Please run dotnet publish first.
    pause
    exit /b 1
)

if not exist "%MODEL_DST%" (
    if exist "%MODEL_SRC%\model.onnx" (
        if not exist "%MODEL_DST_DIR%" mkdir "%MODEL_DST_DIR%"
        mklink /J "%MODEL_DST%" "%MODEL_SRC%" >nul 2>&1
        if errorlevel 1 (
            echo [INFO] mklink failed, copying model files instead...
            xcopy "%MODEL_SRC%" "%MODEL_DST%\" /E /I /Y >nul
        )
    ) else (
        echo [WARN] Local model not found at %MODEL_SRC%. App will show model setup page.
    )
)

start "" "%EXE%"
endlocal
