using System.Text;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MareaBrava.Domain.Entities;
using MareaBrava.Domain.Enums;
using MareaBrava.Infrastructure.Data;

namespace MareaBrava.WebUI.Controllers;

[ApiController]
[Route("api/[controller]")]
[Microsoft.AspNetCore.Authorization.Authorize]
public class VentasController : ControllerBase
{
    private readonly MareaBravaDbContext _context;
    private readonly ILogger<VentasController> _logger;
    private static readonly TimeZoneInfo ZonaHorariaMexico = TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City");

    public VentasController(MareaBravaDbContext context, ILogger<VentasController> logger)
    {
        _context = context;
        _logger = logger;
    }

    [HttpPost]
    public async Task<IActionResult> CrearVenta([FromBody] CrearVentaDto dto)
    {
        if (dto.Lineas == null || !dto.Lineas.Any())
            return BadRequest(new { error = "El ticket no contiene prendas." });

        if (dto.Lineas.Any(l => l.Cantidad <= 0))
            return BadRequest(new { error = "La cantidad de cada prenda debe ser mayor que cero." });

        if (!Enum.IsDefined(typeof(MetodoPago), dto.MetodoPago))
            return BadRequest(new { error = "El método de pago no es válido." });

        if (dto.DescuentoPorcentaje < 0 || dto.DescuentoPorcentaje > 100)
            return BadRequest(new { error = "El descuento debe estar entre 0 y 100%." });

        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var usuarioId))
            return Unauthorized();

        if (!await _context.CortesCaja.AnyAsync(c => c.Abierto))
            return BadRequest(new { error = "No existe un turno de caja abierto." });

        if (dto.MetodoPago == (int)MetodoPago.Efectivo && dto.EfectivoRecibido < 0)
            return BadRequest(new { error = "El efectivo recibido no puede ser negativo." });

        var prendaIds = dto.Lineas.Where(l => l.PrendaId.HasValue).Select(l => l.PrendaId!.Value).ToList();
        var prendas = await _context.Prendas.Where(p => prendaIds.Contains(p.Id)).ToListAsync();

        decimal totalVenta = 0;
        var detalles = new List<DetalleVenta>();

        foreach (var linea in dto.Lineas)
        {
            if (!linea.PrendaId.HasValue)
            {
                if (!dto.EsVentaDesarmada || string.IsNullOrWhiteSpace(linea.Descripcion) || linea.PrecioUnitario <= 0)
                    return BadRequest(new { error = "La pieza genérica requiere descripción, precio y venta desarmada." });

                detalles.Add(new DetalleVenta
                {
                    Cantidad = linea.Cantidad,
                    PrecioUnitario = linea.PrecioUnitario,
                    Descripcion = linea.Descripcion.Trim()
                });
                totalVenta += linea.PrecioUnitario * linea.Cantidad;
                continue;
            }

            var prenda = prendas.FirstOrDefault(p => p.Id == linea.PrendaId);
            if (prenda == null || !prenda.Activo)
                return BadRequest(new { error = $"La prenda con ID {linea.PrendaId} no existe o está inactiva." });

            if (prenda.StockActual < linea.Cantidad)
                return BadRequest(new { error = $"Stock insuficiente para '{prenda.Nombre}'. Disponibles: {prenda.StockActual}" });

            prenda.StockActual -= linea.Cantidad;

            var detalle = new DetalleVenta
            {
                PrendaId = prenda.Id,
                Cantidad = linea.Cantidad,
                PrecioUnitario = prenda.PrecioVenta
            };

            totalVenta += detalle.PrecioUnitario * detalle.Cantidad;
            detalles.Add(detalle);
        }

        var descuentoMonto = decimal.Round(totalVenta * dto.DescuentoPorcentaje / 100m, 2);
        var totalConDescuento = totalVenta - descuentoMonto;
        var cambio = dto.MetodoPago == (int)MetodoPago.Efectivo
            ? Math.Max(0, dto.EfectivoRecibido - totalConDescuento)
            : 0;
        var fechaVentaUtc = DateTime.UtcNow;
        var consecutivo = await _context.Ventas.CountAsync() + 1;
        var numeroTicket = $"MB-{fechaVentaUtc:yyyyMMdd}-{consecutivo:D4}";

        var venta = new Venta
        {
            NumeroTicket = numeroTicket,
            UsuarioId = usuarioId,
            MetodoPago = (MetodoPago)dto.MetodoPago,
            Subtotal = totalVenta,
            DescuentoPorcentaje = dto.DescuentoPorcentaje,
            DescuentoMonto = descuentoMonto,
            Total = totalConDescuento,
            EfectivoRecibido = dto.EfectivoRecibido,
            Cambio = cambio,
            EsVentaDesarmada = dto.EsVentaDesarmada,
            NotaAdministrativa = dto.EsVentaDesarmada ? "Revisar y ajustar stock del conjunto por venta desarmada." : null,
            Detalles = detalles,
            Activo = true,
            FechaVenta = fechaVentaUtc,
            FechaCreacion = fechaVentaUtc
        };

        _context.Ventas.Add(venta);
        await _context.SaveChangesAsync();

        return Ok(new
        {
            venta.Id,
            venta.NumeroTicket,
            venta.Total,
            venta.Subtotal,
            venta.DescuentoMonto,
            venta.EfectivoRecibido,
            venta.Cambio,
            venta.EsVentaDesarmada,
            venta.FechaCreacion,
            venta.MetodoPago
        });
    }

    [HttpPost("sincronizar-lote")]
    public async Task<IActionResult> SincronizarLote([FromBody] List<VentaOfflineDto> ventasOffline)
    {
        if (ventasOffline == null || !ventasOffline.Any())
            return Ok(new { procesadas = 0, mensaje = "No hay ventas para sincronizar." });

        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var usuarioId))
            return Unauthorized();

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            if (!await _context.CortesCaja.AnyAsync(c => c.Abierto))
                return BadRequest(new { error = "No existe un turno de caja abierto." });

            int procesadas = 0;

            foreach (var vOff in ventasOffline)
            {
                if (string.IsNullOrWhiteSpace(vOff.FolioTemporal))
                    return BadRequest(new { error = "Cada venta offline debe tener un folio temporal." });

                // El folio temporal funciona como idempotency key: reintentar el lote no duplica ventas.
                if (await _context.Ventas.AnyAsync(v => v.NumeroTicket == vOff.FolioTemporal))
                    continue;

                if (vOff.Lineas == null || vOff.Lineas.Count == 0 || vOff.Lineas.Any(l => l.Cantidad <= 0))
                    return BadRequest(new { error = "Cada venta offline debe contener cantidades mayores que cero." });

                if (!Enum.IsDefined(typeof(MetodoPago), vOff.MetodoPago))
                    return BadRequest(new { error = "El método de pago no es válido." });

                if (vOff.DescuentoPorcentaje < 0 || vOff.DescuentoPorcentaje > 100)
                    return BadRequest(new { error = "El descuento debe estar entre 0 y 100%." });

                if (vOff.MetodoPago == (int)MetodoPago.Efectivo && vOff.EfectivoRecibido < 0)
                    return BadRequest(new { error = "El efectivo recibido no puede ser negativo." });

                var prendaIds = vOff.Lineas.Where(l => l.PrendaId.HasValue).Select(l => l.PrendaId!.Value).ToList();
                var prendas = await _context.Prendas.Where(p => prendaIds.Contains(p.Id)).ToListAsync();

                decimal totalVenta = 0;
                var detalles = new List<DetalleVenta>();

                foreach (var linea in vOff.Lineas)
                {
                    if (!linea.PrendaId.HasValue)
                    {
                        if (!vOff.EsVentaDesarmada || string.IsNullOrWhiteSpace(linea.Descripcion) || linea.PrecioUnitario <= 0)
                            return BadRequest(new { error = "La pieza genérica requiere descripción y precio." });

                        detalles.Add(new DetalleVenta { Cantidad = linea.Cantidad, PrecioUnitario = linea.PrecioUnitario, Descripcion = linea.Descripcion.Trim() });
                        totalVenta += linea.PrecioUnitario * linea.Cantidad;
                        continue;
                    }

                    var prenda = prendas.FirstOrDefault(p => p.Id == linea.PrendaId);
                    if (prenda == null || !prenda.Activo)
                        return BadRequest(new { error = $"La prenda con ID {linea.PrendaId} no existe o está inactiva." });

                    if (prenda.StockActual < linea.Cantidad)
                        return BadRequest(new { error = $"Stock insuficiente para '{prenda.Nombre}'." });

                    prenda.StockActual -= linea.Cantidad;

                    var detalle = new DetalleVenta
                    {
                        PrendaId = prenda.Id,
                        Cantidad = linea.Cantidad,
                        PrecioUnitario = prenda.PrecioVenta
                    };

                    totalVenta += detalle.PrecioUnitario * detalle.Cantidad;
                    detalles.Add(detalle);
                }

                var descuentoMonto = decimal.Round(totalVenta * vOff.DescuentoPorcentaje / 100m, 2);
                var totalConDescuento = totalVenta - descuentoMonto;
                var cambio = vOff.MetodoPago == (int)MetodoPago.Efectivo
                    ? Math.Max(0, vOff.EfectivoRecibido - totalConDescuento)
                    : 0;
                var fechaVentaUtc = vOff.FechaLocal != default
                    ? vOff.FechaLocal.ToUniversalTime()
                    : DateTime.UtcNow;

                var venta = new Venta
                {
                    NumeroTicket = vOff.FolioTemporal,
                    UsuarioId = usuarioId,
                    MetodoPago = (MetodoPago)vOff.MetodoPago,
                    Subtotal = totalVenta,
                    DescuentoPorcentaje = vOff.DescuentoPorcentaje,
                    DescuentoMonto = descuentoMonto,
                    Total = totalConDescuento,
                    EfectivoRecibido = vOff.EfectivoRecibido,
                    Cambio = cambio,
                    EsVentaDesarmada = vOff.EsVentaDesarmada,
                    NotaAdministrativa = vOff.EsVentaDesarmada ? "Revisar y ajustar stock del conjunto por venta desarmada." : null,
                    Detalles = detalles,
                    Activo = true,
                    FechaVenta = fechaVentaUtc,
                    FechaCreacion = fechaVentaUtc
                };

                _context.Ventas.Add(venta);
                procesadas++;
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok(new { procesadas, mensaje = $"Se sincronizaron exitosamente {procesadas} venta(s) fuera de línea." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al sincronizar ventas offline");
            await transaction.RollbackAsync();
            return StatusCode(500, new { error = "No se pudieron sincronizar las ventas. Se conservarán localmente para reintentar." });
        }
    }

    [HttpGet]
    public async Task<IActionResult> ObtenerHistorial([FromQuery] DateTime? desde, [FromQuery] DateTime? hasta)
    {
        var query = _context.Ventas
            .Include(v => v.Usuario)
            .Include(v => v.Detalles)
                .ThenInclude(d => d.Prenda)
            .AsQueryable();

        if (desde.HasValue)
        {
            var fechaInicioUtc = DateTime.SpecifyKind(desde.Value.Date, DateTimeKind.Utc);
            query = query.Where(v => v.FechaCreacion >= fechaInicioUtc);
        }

        if (hasta.HasValue)
        {
            var fechaFinUtc = DateTime.SpecifyKind(hasta.Value.Date.AddDays(1).AddTicks(-1), DateTimeKind.Utc);
            query = query.Where(v => v.FechaCreacion <= fechaFinUtc);
        }

        var ventas = await query
            .OrderByDescending(v => v.FechaCreacion)
            .Select(v => new
            {
                v.Id,
                v.NumeroTicket,
                v.FechaCreacion,
                v.MetodoPago,
                v.Total,
                v.Subtotal,
                v.DescuentoPorcentaje,
                v.DescuentoMonto,
                v.EfectivoRecibido,
                v.Cambio,
                v.EsVentaDesarmada,
                v.NotaAdministrativa,
                v.Activo,
                Cajero = v.Usuario != null ? v.Usuario.NombreCompleto : "Staff",
                TotalCosto = v.Detalles.Sum(d => d.Prenda != null ? d.Prenda.PrecioCosto * d.Cantidad : 0),
                GananciaNeta = v.Total - v.Detalles.Sum(d => d.Prenda != null ? d.Prenda.PrecioCosto * d.Cantidad : 0),
                TotalPiezas = v.Detalles.Sum(d => d.Cantidad),
                Lineas = v.Detalles.Select(d => new
                {
                    d.PrendaId,
                    Nombre = d.Prenda != null ? d.Prenda.Nombre : (d.Descripcion ?? "Pieza desarmada"),
                    Sku = d.Prenda != null ? d.Prenda.Sku : "",
                    Color = d.Prenda != null ? d.Prenda.Color : "",
                    Talla = d.Prenda != null ? (int)d.Prenda.Talla : 3,
                    TipoPieza = d.Prenda != null ? (int?)d.Prenda.TipoPieza : null,
                    d.Cantidad,
                    d.PrecioUnitario,
                    Subtotal = d.PrecioUnitario * d.Cantidad
                })
            })
            .ToListAsync();

        var ventasUtc = ventas.Select(v => new VentaHistorialResponse
        {
            Id = v.Id,
            NumeroTicket = v.NumeroTicket,
            FechaCreacion = DateTime.SpecifyKind(v.FechaCreacion, DateTimeKind.Utc),
            MetodoPago = v.MetodoPago,
            Total = v.Total,
            Subtotal = v.Subtotal,
            DescuentoPorcentaje = v.DescuentoPorcentaje,
            DescuentoMonto = v.DescuentoMonto,
            EfectivoRecibido = v.EfectivoRecibido,
            Cambio = v.Cambio,
            EsVentaDesarmada = v.EsVentaDesarmada,
            NotaAdministrativa = v.NotaAdministrativa,
            Activo = v.Activo,
            Cajero = v.Cajero,
            TotalCosto = v.TotalCosto,
            GananciaNeta = v.GananciaNeta,
            TotalPiezas = v.TotalPiezas,
            Lineas = v.Lineas.Select(l => new LineaVentaHistorialResponse
            {
                PrendaId = l.PrendaId,
                Nombre = l.Nombre,
                Sku = l.Sku,
                Color = l.Color,
                Talla = l.Talla,
                TipoPieza = l.TipoPieza,
                Cantidad = l.Cantidad,
                PrecioUnitario = l.PrecioUnitario,
                Subtotal = l.Subtotal
            }).ToList()
        });

        return Ok(ventasUtc);
    }

    [HttpPost("{id}/cancelar")]
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Administrador")]
    public async Task<IActionResult> CancelarVenta(int id)
    {
        var venta = await _context.Ventas
            .Include(v => v.Detalles)
                .ThenInclude(d => d.Prenda)
            .FirstOrDefaultAsync(v => v.Id == id);

        if (venta == null) return NotFound(new { error = "Venta no encontrada." });
        if (!venta.Activo) return BadRequest(new { error = "Esta venta ya fue cancelada anteriormente." });

        foreach (var detalle in venta.Detalles)
        {
            if (detalle.Prenda != null)
            {
                detalle.Prenda.StockActual += detalle.Cantidad;
            }
        }

        venta.Activo = false;
        venta.FechaModificacion = DateTime.UtcNow;

        await _context.SaveChangesAsync();
        return Ok(new { mensaje = $"Venta {venta.NumeroTicket} cancelada exitosamente." });
    }

    [HttpGet("exportar-excel")]
    [Microsoft.AspNetCore.Authorization.Authorize(Roles = "Administrador")]
    public async Task<IActionResult> ExportarVentasExcel([FromQuery] DateTime? desde, [FromQuery] DateTime? hasta)
    {
        var query = _context.Ventas
            .Include(v => v.Usuario)
            .Include(v => v.Detalles)
                .ThenInclude(d => d.Prenda)
            .AsQueryable();

        if (desde.HasValue)
        {
            var fechaInicioUtc = DateTime.SpecifyKind(desde.Value.Date, DateTimeKind.Utc);
            query = query.Where(v => v.FechaCreacion >= fechaInicioUtc);
        }

        if (hasta.HasValue)
        {
            var fechaFinUtc = DateTime.SpecifyKind(hasta.Value.Date.AddDays(1).AddTicks(-1), DateTimeKind.Utc);
            query = query.Where(v => v.FechaCreacion <= fechaFinUtc);
        }

        var ventas = await query.OrderByDescending(v => v.FechaCreacion).ToListAsync();

        var builder = new StringBuilder();
        builder.AppendLine("sep=,");
        builder.AppendLine("Folio,Fecha,Hora,Cajera,Metodo de Pago,Prendas,Total Costo,Total Venta,Ganancia Neta,Estado");

        foreach (var v in ventas)
        {
            var fechaMexico = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(v.FechaCreacion, DateTimeKind.Utc), ZonaHorariaMexico);
            var fecha = fechaMexico.ToString("dd/MM/yyyy");
            var hora = fechaMexico.ToString("HH:mm:ss");
            var metodo = v.MetodoPago.ToString();
            var totalCosto = v.Detalles.Sum(d => d.Prenda != null ? d.Prenda.PrecioCosto * d.Cantidad : 0);
            var ganancia = v.Total - totalCosto;
            var estado = v.Activo ? "Completada" : "Cancelada";
            var cajero = v.Usuario != null ? v.Usuario.NombreCompleto : "Staff";
            var prendasTexto = string.Join(" | ", v.Detalles.Select(d => $"{d.Cantidad}x {(d.Prenda != null ? d.Prenda.Nombre : "Item")} ({(d.Prenda != null ? d.Prenda.Talla.ToString() : "")})"));

            builder.AppendLine($"\"{v.NumeroTicket}\",\"{fecha}\",\"{hora}\",\"{cajero}\",\"{metodo}\",\"{prendasTexto}\",{totalCosto},{v.Total},{ganancia},\"{estado}\"");
        }

        var encoding = Encoding.UTF8;
        var preamble = encoding.GetPreamble();
        var bytes = encoding.GetBytes(builder.ToString());
        var finalBytes = preamble.Concat(bytes).ToArray();

        var nombreArchivo = $"MareaBrava_Ventas_{TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, ZonaHorariaMexico):yyyyMMdd_HHmm}.csv";
        return File(finalBytes, "text/csv; charset=utf-8", nombreArchivo);
    }

    private sealed class VentaHistorialResponse
    {
        public int Id { get; set; }
        public string NumeroTicket { get; set; } = string.Empty;
        public DateTime FechaCreacion { get; set; }
        public MetodoPago MetodoPago { get; set; }
        public decimal Total { get; set; }
        public decimal Subtotal { get; set; }
        public decimal DescuentoPorcentaje { get; set; }
        public decimal DescuentoMonto { get; set; }
        public decimal EfectivoRecibido { get; set; }
        public decimal Cambio { get; set; }
        public bool EsVentaDesarmada { get; set; }
        public string? NotaAdministrativa { get; set; }
        public bool Activo { get; set; }
        public string Cajero { get; set; } = string.Empty;
        public decimal TotalCosto { get; set; }
        public decimal GananciaNeta { get; set; }
        public int TotalPiezas { get; set; }
        public List<LineaVentaHistorialResponse> Lineas { get; set; } = new();
    }

    private sealed class LineaVentaHistorialResponse
    {
        public int? PrendaId { get; set; }
        public string Nombre { get; set; } = string.Empty;
        public string Sku { get; set; } = string.Empty;
        public string Color { get; set; } = string.Empty;
        public int Talla { get; set; }
        public int? TipoPieza { get; set; }
        public int Cantidad { get; set; }
        public decimal PrecioUnitario { get; set; }
        public decimal Subtotal { get; set; }
    }
}

public class CrearVentaDto
{
    public int UsuarioId { get; set; }
    public int MetodoPago { get; set; }
    public decimal DescuentoPorcentaje { get; set; }
    public decimal EfectivoRecibido { get; set; }
    public bool EsVentaDesarmada { get; set; }
    public List<LineaVentaDto> Lineas { get; set; } = new();
}

public class LineaVentaDto
{
    public int? PrendaId { get; set; }
    public int Cantidad { get; set; }
    public string? Descripcion { get; set; }
    public decimal PrecioUnitario { get; set; }
}

public class VentaOfflineDto
{
    public string FolioTemporal { get; set; } = string.Empty;
    public int UsuarioId { get; set; }
    public int MetodoPago { get; set; }
    public decimal TotalEstimado { get; set; }
    public decimal DescuentoPorcentaje { get; set; }
    public decimal EfectivoRecibido { get; set; }
    public bool EsVentaDesarmada { get; set; }
    public DateTime FechaLocal { get; set; }
    public List<LineaVentaDto> Lineas { get; set; } = new();
}