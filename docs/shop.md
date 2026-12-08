# Contrato Shop para o totem

A integração usa os caminhos e o formato geral do exemplar Shop. O pedido representa uma doação de valor livre e o pagamento é concluído pela ponte SiTef do terminal. O catálogo expõe um item e a consulta de pedido mantém os campos de venda do exemplar. [APIs para Shop](https://cookie-liver-e49.notion.site/APIS-PARA-SHOP-223834b5494f8082a092fcc06d9eb994)

| Método e rota | Comportamento no totem |
| --- | --- |
| `POST /auth` | Recebe `idPartner` e `secret`. Retorna `token`, `expires_in` e `token_type`. |
| `GET /catalog` | Retorna um item de valor livre. Use seu `codigo_saipos` como `integration_code` no pedido. |
| `POST /order` | Cria a doação e devolve `conflict` e `sale_number`. Se `payment_types` estiver preenchido, solicita a operação correspondente à ponte. |
| `GET /sale-status-by-table-or-pad?table={referencia}` | Consulta situação do pedido, total, item e dados do pagamento. |
| `PUT /close-sale` | Fecha o pedido depois da confirmação SiTef. |
| `POST /fiscal-request` | Recurso opcional do exemplar. Responde `501` até existir integração de NF-e. O comprovante SiTef continua disponível no pagamento. |

Envie `Accept: application/json`, `Content-Type: application/json` quando enviar um corpo JSON, e `Authorization: Bearer <token>` nas rotas protegidas. `cod_store` deve ser o código cadastrado para o parceiro. Esse código identifica a integração Shop e tem configuração própria. A credencial de parceiro obtém acesso ao terminal associado. Cada terminal usa um único `cod_store`.

## Catálogo e criação

`GET /catalog` segue o formato de lista plana do exemplar. O item usa `codigo_saipos: "DOACAO"`, `id_store_item: 1`, `tipo: "PRATO"` como identificador de formato do catálogo, e `item: "Doação"`. `variable_price: true` indica que `price: 0` é um valor inicial de exibição. O doador escolhe um valor positivo em reais e o frontend envia o total.

Exemplo de `POST /order` para Pix no totem de demonstração.

```json
{
  "order_id": "doacao-2026-0001",
  "display_id": "1001",
  "cod_store": "1",
  "created_at": "2026-12-08T14:00:00Z",
  "notes": "",
  "total_discount": 0,
  "total_amount": 15.29,
  "customer": {
    "id": "",
    "name": "Pessoa de teste",
    "phone": "(91) 90000-0000",
    "cpf": "529.982.247-25",
    "accept_receive_communication": false
  },
  "order_method": {
    "mode": "TAKEOUT",
    "scheduled": false
  },
  "items": [
    {
      "integration_code": "DOACAO",
      "desc_item": "Doação",
      "quantity": 1,
      "unit_price": 15.29,
      "choice_items": []
    }
  ],
  "payment_types": [
    {
      "code": "PARTNER_PAYMENT",
      "amount": 15.29,
      "change_for": 0,
      "complement": "pix",
      "type": "ONLINE"
    }
  ]
}
```

- `customer.cpf` estende o exemplar para atender à identificação do doador. Se o CPF já vier em `customer.id`, `customer.cpf` pode ser omitido. O aceite de comunicação é opcional.
- A doação tem um item de quantidade `1`, sem complementos ou desconto. `unit_price` e `total_amount` devem ser iguais. O relógio do servidor registra `created_at` em UTC e o total é armazenado em centavos.
- O atendimento presencial aceita `TAKEOUT`, `COUNTER` ou `BALCAO`, com `scheduled: false`. O corpo também pode omitir `order_method`.
- Em `payment_types.complement`, use `pix`, `credito` ou `debito`. `amount` é o valor da doação e `change_for` é `0`. Quando enviados, `code` e `type` usam `PARTNER_PAYMENT` e `ONLINE`. A lista pode ser omitida ou enviada vazia para criar a intenção e iniciar o pagamento em outro momento.
- A resposta de criação usa HTTP `200` com `{"conflict":false,"sale_number":1}`. Repetir o mesmo `order_id` com os mesmos dados operacionais devolve o mesmo número. Alterar os dados da doação com o mesmo ID retorna `409` com `conflict: true` e o número já atribuído. Outras falhas, como terminal ocupado, retornam `ProblemDetails`.

## Consulta, pagamento e fechamento

Consulte `GET /sale-status-by-table-or-pad?table=1001` e use `display_id` como referência da mesa ou balcão. A pesquisa também aceita `order_id` ou `sale_number` em `table` como alternativas. Se houver coincidência, prevalece `display_id`, depois `order_id` e então `sale_number`. Em cada caso vem o pedido de maior `sale_number` da loja do parceiro. Use `?order_id=doacao-2026-0001` para buscar diretamente pelo ID externo.

O retorno inclui `customer`, `created_at`, `notes`, `totalDiscount`, `totalIncrease`, `discountReason`, `increaseReason`, `totalValue`, `totalItems`, `items`, `paymentsAlreadyMade` e `order_id`. As extensões `display_id`, `cod_store`, `sale_number`, `donation_id`, `status`, `closed_at` e `payment` permitem acompanhar a doação. `paymentsAlreadyMade` recebe o pagamento quando confirmado. Enquanto a ponte processa o Pix, renderize `payment.qrCode`. CPF e telefone ficam fora da consulta.

O mesmo JWT pode chamar `POST /api/v1/doacoes/{donation_id}/pagamentos` para iniciar uma tentativa e `POST /api/v1/pagamentos/{payment.id}/cancelar` para pedir o cancelamento. O fluxo completo e os estados constam na documentação de integração. [Integração da API](integracao.md)

Após a aprovação, envie `PUT /close-sale?cod_store=1&order_id=doacao-2026-0001` ou use o corpo abaixo. Quando os dois formatos estiverem na mesma requisição, os valores devem coincidir.

```json
{
  "order_id": "doacao-2026-0001",
  "cod_store": "1"
}
```

O retorno de fechamento contém `status: "closed"`, `order_id`, `cod_store`, `sale_number` e `closed_at`. É seguro repetir o fechamento. Se a ponte ainda não confirmou o pagamento, a API responde `409` e o pedido permanece aberto.
