# Protocolo do QCY Buds (vendor 6518) — RCSP da Jieli

Verificado em 2026-12-01 com captura do app oficial (Android, HCI snoop) e leitura ao vivo pelo
DeskBuds. Firmware V0.2.0.5. Endereços MAC omitidos.

## Conexão

- O fone anuncia dados QCY (`0x521C`, vendor `6518`) e um periférico BLE chamado **"QCY Buds-APP"**.
- Esse periférico expõe `1800` e **`A002`**: `0001` (escrita sem resposta) e `0002` (notificação).
- Não há `A001` nem as características diretas (`0007`, `0008`, `000B`, `000D`).
- Nenhum handshake é necessário: basta assinar `0002` e enviar comandos.

## Moldura

```
FE DC BA | flags | opcode | tamanho (2 bytes, big-endian) | corpo | EF
```

| flags | significado | corpo |
|---|---|---|
| `C0` | comando, espera resposta | sequência + parâmetros |
| `80` | aviso do fone, sem resposta | sequência + parâmetros |
| `00` | resposta | status + sequência + parâmetros |

Respostas longas chegam fragmentadas em notificações de 20 bytes.

## Comandos observados

| Opcode | Uso | Exemplo (captura) |
|---|---|---|
| `C1` | ler ajustes por máscara (big-endian) | `C1 FFFFFFFF` (todos), `C1 00000D21` (sondagem a cada 30 s) |
| `C0` | gravar um ajuste (LTV) | `C0 02 05 02` modo jogo ligado |
| `07` | ler sistema | `07 FF 00000010` → EQ |
| `08` | gravar sistema | `08 FF 0C 04 <modo> 7F×10` → preset |
| `09` | aviso do fone com o EQ atual | `09 FF 0C 04 04 …` |
| `FF` | túnel para comandos QCY clássicos (sem moldura FF) | `FF FE 01 14` → `14 04 FFFF 0000` |
| `03` | informações do alvo | (contém MACs; o DeskBuds não usa) |

## Ajustes (LTV: tamanho, tipo, valor)

| Tipo | Conteúdo | Valores |
|---|---|---|
| `00` | bateria | E, D, estojo (bits 0–6 %, `00` = sem leitura) |
| `01` | nome | UTF-8, ex.: "QCY Buds" |
| `02` | gestos | trincas *lado (1 E, 2 D), gesto, função*; gestos `01–05` e `81–85` |
| `05` | modo jogo | `01` desligado, `02` ligado |
| `08`, `0A`, `0C`, `09` | desconhecidos | `0C` = `0x32` (50), `09` = "JL00" |

Funções de gesto: `00` nenhuma, `01` tocar/pausar, `02` anterior, `03` próxima, `04` assistente,
`07` modo jogo (tabela do Quicky). Gravar um gesto: `C0 04 02 <lado> <gesto> <função>`.
Gestos `81–85` usam a função `80` e não são exibidos nem alterados pelo DeskBuds.

## EQ

Modo 1-based: `1` Padrão · `2` Pop · `3` Graves fortes · `4` Rock · `5` Suave · `6` Clássico
(Padrão e Rock confirmados na captura; os demais seguem a ordem do catálogo oficial).
O EQ personalizado não foi capturado e fica desligado.

## Localizar fone

O app oficial **não envia comando Bluetooth**: ele toca o som pelo áudio. O DeskBuds faz o mesmo,
com bipes em um só canal pela saída de áudio do Windows.

## Ainda não capturado

Modo sono, balanço, renomear, EQ personalizado, restaurar padrões e apagar pareamentos. Esses
controles ficam bloqueados até existir uma captura, para nunca enviar comandos às cegas.
