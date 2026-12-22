@echo off
cd /d "%~dp0"
if exist "src\PH.Runtime\bin\Release\net10.0\PH.Runtime.exe" (
    "src\PH.Runtime\bin\Release\net10.0\PH.Runtime.exe" %*
) else if exist "src\PH.Runtime\bin\Debug\net10.0\PH.Runtime.exe" (
    "src\PH.Runtime\bin\Debug\net10.0\PH.Runtime.exe" %*
) else (
    echo PH.Runtime.exe no encontrado. Compilando solucion en modo Release...
    dotnet build PhantomHourglass.sln -c Release
    "src\PH.Runtime\bin\Release\net10.0\PH.Runtime.exe" %*
)
if errorlevel 1 pause
