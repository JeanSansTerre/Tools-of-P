; No Roll: placed at the start of ULActMgrComponent::ProcessCommand(this=rcx, TargetActor=rdx, FName Command=r8, ...).
; Returns at once when the cheat is on, this is the player's ActMgr and the command is one of the blocked names.
; The stolen prologue bytes and "jmp [rip+0]; dq resume" are appended after 'orig' at runtime.
bits 64
default rel
start:
    jmp code
    align 8
enabled: dd 0          ; +0x08
mode:    dd 0          ; +0x0C  0 = FName in r8 by value, 1 = r8 points to the FName
actmgr:  dq 0          ; +0x10
name0:   dq 0          ; +0x18
name1:   dq 0          ; +0x20
name2:   dq 0          ; +0x28
code:                  ; +0x30
    cmp dword [enabled], 0
    je orig
    cmp rcx, [actmgr]
    jne orig
    cmp dword [mode], 0
    jne byref
    cmp r8, [name0]
    je block
    cmp r8, [name1]
    je block
    cmp r8, [name2]
    je block
    jmp orig
byref:
    push rax
    mov rax, [r8]
    cmp rax, [name0]
    je popblock
    cmp rax, [name1]
    je popblock
    cmp rax, [name2]
    je popblock
    pop rax
    jmp orig
popblock:
    pop rax
block:
    ret
orig:
