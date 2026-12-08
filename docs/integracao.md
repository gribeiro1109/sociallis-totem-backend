# Integração da API do totem

As rotas Shop usam o JWT emitido pelo `POST /auth` e representam a doação como pedido. As rotas `/api/v1` expõem operações de doação, pagamento, administração e troca de informações com a ponte local do SiTef. O JSON da API completa está em `GET /openapi/v1.json`. [Contrato Shop](shop.md)

## Recursos do totem

| Método e rota | Acesso e resposta |
| --- | --- |
| `GET /api/v1/terminal` | Credencial do terminal ou JWT Shop. Retorna `id`, `entidadeId` e `nome` do terminal. |
| `GET /api/v1/entidades` | Público. Lista entidades ativas. |
| `GET /api/v1/entidades/{entidadeId}/avisos` | Público. Lista avisos com `id`, `titulo`, `descricao` e `atualizadoEm`. |
| `GET /api/v1/entidades/{entidadeId}/avisos/{avisoId}` | Público. Retorna um aviso. |
| `GET /api/v1/entidades/{entidadeId}/programacao` | Público. Lista as imagens disponíveis como `posicao`, `atualizadoEm` e `imagemUrl`. |
| `GET /api/v1/entidades/{entidadeId}/programacao/{posicao}` | Público. Retorna `image/jpeg` e `ETag`. |
| `POST /api/v1/doacoes` | Credencial do terminal ou JWT Shop. Cria a intenção de doação. |
| `GET /api/v1/doacoes/{doacaoId}` | Credencial do terminal ou JWT Shop. Consulta doação e o último pagamento. |
| `POST /api/v1/doacoes/{doacaoId}/pagamentos` | Credencial do terminal ou JWT Shop. Abre uma tentativa de pagamento. |
| `GET /api/v1/pagamentos/{pagamentoId}` | Credencial do terminal ou JWT Shop. Consulta tentativa, QR Pix e comprovante do cliente quando disponíveis. |
| `POST /api/v1/pagamentos/{pagamentoId}/cancelar` | Credencial do terminal ou JWT Shop. Cancela uma tentativa na fila ou solicita à ponte o cancelamento da operação em andamento. |
| `POST /api/v1/pagamentos/{pagamentoId}/comprovante/sms` | Credencial do terminal ou JWT Shop. Solicita o envio opcional com `{"confirmarEnvio":true}`. |
| `GET /api/v1/pagamentos/{pagamentoId}/comprovante/sms` | Credencial do terminal ou JWT Shop. Consulta o estado do envio. |

Envie a credencial em `Authorization: Bearer <credencial>` e `Content-Type: application/json` ao enviar JSON. Inclua uma `Idempotency-Key` nos dois POSTs de criação. Use uma chave por operação e reutilize a mesma quando repetir uma requisição. Reusar a chave com outro conteúdo retorna `409`. Os POSTs retornam `201` com o recurso persistido e `Location`. Os erros da API usam `application/problem+json` com `status`, `title`, `code` e `traceId`.

O cadastro exige nome, CPF brasileiro válido e telefone com DDD. O aceite de comunicação é opcional e o padrão é `false`. `valor` é um número JSON em reais e aceita até duas casas decimais. O servidor grava o valor em centavos, atribui a origem `1` e retorna a data em UTC.

```json
{
  "nome": "Pessoa de teste",
  "cpf": "529.982.247-25",
  "celular": "(91) 90000-0000",
  "aceitaReceberComunicacao": false,
  "valor": 15.29
}
```

Ao abrir a tentativa, envie `{"formaPagamento":"pix"}`, `{"formaPagamento":"credito"}` ou `{"formaPagamento":"debito"}`. O frontend pode consultar o pagamento em intervalos de 1 a 2 segundos enquanto a tela estiver ativa. Renderize o valor de `qrCode` como QR Code do Pix durante a operação. O comprovante pode ser exibido quando a tentativa está `aprovado`.

| Estado da tentativa | Comportamento |
| --- | --- |
| `aguardando_terminal` | Solicitação registrada. A ponte ainda pode assumir. |
| `em_processamento` | A ponte assumiu. A operação pode publicar QR Pix. |
| `cancelamento_solicitado` | A ponte precisa consultar e concluir o pedido de cancelamento. A operação ainda pode ter sido aprovada pelo TEF. |
| `em_conciliacao` | A operação já havia sido assumida e o desfecho está pendente de confirmação. O terminal permanece ocupado. |
| `aprovado` | A ponte confirmou a operação. A doação fica como `confirmada`. |
| `recusado` | O autorizador recusou a operação. Pode-se iniciar nova tentativa com nova chave. |
| `cancelado` | A fila foi cancelada ou a ponte confirmou o cancelamento. |
| `expirado` | O prazo terminou antes de a ponte assumir a tentativa. |

## Ponte local SiTef

O processo local conversa com o pinpad e executa a sessão CliSiTef conforme a distribuição homologada. Use uma credencial `bridge` vinculada ao mesmo terminal da operação.

1. Consulte `GET /api/v1/tef/pagamentos/ativo`. A resposta `204` indica que a fila está vazia.
2. Para `aguardando_terminal`, gere e persista um `operacaoId` e envie `POST /api/v1/tef/pagamentos/{id}/assumir` com `{"operacaoId":"op-123"}`. A primeira atribuição retorna `novaOperacao: true`. A resposta inclui parâmetros SiTef, valor formatado, cupom, data e hora fiscal. As funções são `3` para crédito, `2` para débito e `122` para Pix.
3. Se a resposta foi perdida, repita com o mesmo `operacaoId`. Quando o pagamento já foi assumido, reconcilie o estado durável local antes de qualquer chamada de início ao SiTef. Consultar `GET /api/v1/tef/pagamentos/{id}` recupera os dados para conciliação e as vias gravadas.
4. Durante um Pix, envie `POST /api/v1/tef/pagamentos/{id}/eventos` com `operacaoId`, `eventoId` único, `status: "em_processamento"` e `qrCode` recebido do SDK.
5. Depois da finalização com o TEF, envie `aprovado` com `nsu` ou `referenciaExterna` e as vias, quando disponíveis. Envie `recusado` ou `cancelado` para os resultados correspondentes. Para desfecho desconhecido, envie `em_conciliacao`. O mesmo `eventoId` e corpo podem ser reenviados.

Em caso de reinicialização, preserve a correlação do cupom antes de retomar a operação. O servidor conserva uma única tentativa ativa por terminal. Quando o prazo de uma operação já assumida vence, o servidor mantém a reserva até receber o desfecho de conciliação. O uso com equipamento real exige a ponte local baseada no SDK do integrador e a homologação conjunta do host, loja, terminal, pinpad e finalização. [Finalização SiTef](https://dev.softwareexpress.com.br/docs/clisitef/confirmacao_ou_nao_pagamento/)

Se o doador solicitar a via por SMS, envie `confirmarEnvio: true` após a aprovação e o registro do comprovante. A API utiliza o telefone do cadastro e aceita até 1.600 caracteres na via. A confirmação é específica para o comprovante. O registro de envio impede submissões repetidas para o mesmo pagamento. `aceito` significa que o provedor aceitou a mensagem. `indeterminado` requer verificação operacional antes de tentar um envio externo. [Recurso Messages da Twilio](https://www.twilio.com/docs/messaging/api/message-resource)

### Demonstração em HTTP

Com a API iniciada no modo de demonstração, use os comandos abaixo em um ambiente com `curl` e `jq`. O QR e o comprovante são ilustrativos.

```bash
api=http://localhost:5080
terminal='Authorization: Bearer demo-terminal-sociallis-token-local'
ponte='Authorization: Bearer demo-bridge-sociallis-token-local'
json='Content-Type: application/json'
chave=$(date +%s)

doacao=$(curl -fsS "$api/api/v1/doacoes" -H "$terminal" -H "$json" \
  -H "Idempotency-Key: demo-doacao-$chave" \
  -d '{"nome":"Pessoa de teste","cpf":"52998224725","celular":"91900000000","valor":15.29}' | jq -er '.id')
pagamento=$(curl -fsS "$api/api/v1/doacoes/$doacao/pagamentos" -H "$terminal" -H "$json" \
  -H "Idempotency-Key: demo-pagamento-$chave" -d '{"formaPagamento":"pix"}' | jq -er '.id')

curl -fsS "$api/api/v1/tef/pagamentos/$pagamento/assumir" -H "$ponte" -H "$json" \
  -d "{\"operacaoId\":\"op-$chave\"}"
curl -fsS "$api/api/v1/tef/pagamentos/$pagamento/eventos" -H "$ponte" -H "$json" \
  -d "{\"operacaoId\":\"op-$chave\",\"eventoId\":\"qr\",\"status\":\"em_processamento\",\"qrCode\":\"SIMULACAO-PIX\"}"
curl -fsS "$api/api/v1/tef/pagamentos/$pagamento/eventos" -H "$ponte" -H "$json" \
  -d "{\"operacaoId\":\"op-$chave\",\"eventoId\":\"resultado\",\"status\":\"aprovado\",\"nsu\":\"demo-$chave\",\"comprovanteCliente\":\"Comprovante simulado\"}"
curl -fsS "$api/api/v1/doacoes/$doacao" -H "$terminal" | jq .
```

## Administração e compatibilidade legada

Com a credencial `admin`, use `PUT /api/v1/admin/entidades/{entidadeId}` para gravar `nome` e `ativa`. Use `PUT /api/v1/admin/terminais/{terminalId}` com `entidadeId`, `nome`, `ativo`, `sitefHost`, `sitefLoja`, `sitefTerminal` e `sitefOperador`. Os quatro campos SiTef são fornecidos juntos. As rotas `GET` correspondentes permitem consultar registros ativos e inativos.

Os avisos administrativos estão em `/api/v1/admin/entidades/{entidadeId}/avisos`. Para criar envie `POST` com `titulo` e `descricao`. Use `PUT` e `DELETE` com `/{avisoId}` para editar e remover. Para substituir a programação, envie o JPEG no corpo de `PUT /api/v1/admin/entidades/{entidadeId}/programacao/{posicao}` com `Content-Type: image/jpeg`. Cada posição, `1` ou `2`, aceita até 5 MiB. Use `DELETE` no mesmo caminho para remover.

As três rotas `/totemApi` observadas no cliente legado exigem uma credencial `integration`. `GET /totemApi/Home/ListarEntidades` retorna `id` e `nomeCliente`. `POST /totemApi/Pessoa/InserirPessoa` aceita `nome`, `cpfcnpj`, `numero_Telefone`, `aceita_Receber_Comunicacao` e `entidade`, e retorna o ID numérico como texto puro. Passe esse texto em `id_Pessoa` de `POST /totemApi/Doacao/InserirDoacao` com `valor` em reais como texto, `data_Doacao`, `origem_Doacao: 1` e `id_entidade`. O servidor usa o relógio UTC do registro e cria uma intenção. A autenticação e essas semânticas devem ser consideradas se o cliente histórico for conectá-las diretamente.
