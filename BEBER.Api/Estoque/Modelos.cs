using System.Text.Json;
using BEBER.Api.Classes;

namespace BEBER.Api.Estoque;

public record Receita(int WheyGramas, int AguaMl, int LeiteNinhoGramas, int Sabor, int? Predefinicao = null)
{
    public Dictionary<int, decimal> Itens()
    {
        var itens = new Dictionary<int, decimal> { [7] = AguaMl };
        if (WheyGramas > 0) itens[Sabor] = WheyGramas;
        if (LeiteNinhoGramas > 0) itens[6] = LeiteNinhoGramas;
        return itens;
    }
    public static Receita Predefinida(int id)
    {
        var r = ReceitasPredefinidas.Todas.FirstOrDefault(r => r.Id == id)
            ?? throw new RegraException("Receita predefinida inexistente.", 400);
        return new(r.WheyGramas, r.AguaMl, r.LeiteNinhoGramas, r.Sabor, id);
    }
}
public record ReceitaRequest(string? PedidoId, int WheyGramas, int AguaMl, int LeiteNinhoGramas, Sabores Sabor);
public record PedidoPredefinido(string? PedidoId);
public record EstadoEsp(string? PedidoId, string? Origem, string? Estado, bool? Ocupada,
    string? Mensagem, int EstoqueProtocolo, bool SincronizacaoPendente, Receita? Receita);
public record Reservatorio(int Id, string Nome, string Unidade, decimal Capacidade, decimal Quantidade);
public record PedidoSalvo(string Id, string Origem, string Estado, Receita Receita, bool EstoqueDescontado,
    DateTime CriadoEm, DateTime AtualizadoEm, string? Observacao);
public record AjusteRequest(string Acao, decimal? Quantidade, decimal? Capacidade, string Motivo);
public record LoginRequest(string Usuario, string Senha);
public record EncerrarRequest(string Motivo);
public class RegraException(string mensagem, int status = 409) : Exception(mensagem)
{
    public int Status { get; } = status;
}
public static class JsonConfig
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
