# A piped core handler ignores a zero limit; one byte makes Linux skip the handler.
if [[ ${OSTYPE:-} == linux* ]] && command -v prlimit >/dev/null 2>&1; then
    prlimit --pid "$BASHPID" --core=1:1 2>/dev/null || :
fi
