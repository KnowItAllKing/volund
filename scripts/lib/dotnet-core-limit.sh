# Limit core dump size for dotnet and its child processes on Linux.
if [[ ${OSTYPE:-} == linux* ]] && command -v prlimit >/dev/null 2>&1; then
    prlimit --pid "$BASHPID" --core=1:1 2>/dev/null || :
fi
