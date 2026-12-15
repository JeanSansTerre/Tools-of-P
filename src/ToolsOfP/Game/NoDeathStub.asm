; Damage-write detour for "mov [rdi+0Ch],eax / mov rcx,rdi" in the stat value setter (FLStatData*, new value in eax).
; If rdi is one of the HP entries listed at +0x100 (zero-terminated, 15 max), the new value is floored at 1 (No Death).
; Otherwise, if One-Shot Kill is on (+0x188 nonzero), any drop of an HP stat (type 1) other than the player's
; (+0x190) goes straight to 0.
; +0x180: return address (the instruction after the patched 6 bytes).
bits 64
default rel
org 0
    lea rcx, [rel $$+0x100]
.loop:
    cmp qword [rcx], 0
    je .notlisted
    cmp [rcx], rdi
    je .floor
    add rcx, 8
    jmp .loop
.floor:
    cmp eax, 1
    jge .write
    mov eax, 1
    jmp .write
.notlisted:
    cmp dword [rel $$+0x188], 0
    je .write
    cmp byte [rdi+0x08], 1
    jne .write
    cmp rdi, [rel $$+0x190]
    je .write
    cmp eax, [rdi+0x0C]
    jge .write
    xor eax, eax
.write:
    mov [rdi+0x0C], eax
    mov rcx, rdi
    jmp [rel $$+0x180]
