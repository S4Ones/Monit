using System.Text.Json;
using Microsoft.OpenApi.Models;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Monit
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo
                {
                    Title = "Monit API",
                    Version = "v1",
                    Description = "API with monitoring and Swagger"
                });
            });

            // Правильная конфигурация OpenTelemetry
            builder.Services.AddOpenTelemetry()
                .WithMetrics(metrics =>
                {
                    metrics.AddAspNetCoreInstrumentation()
                           .AddHttpClientInstrumentation()
                           .AddMeter("Microsoft.AspNetCore.Hosting")
                           .AddMeter("Microsoft.AspNetCore.Server.Kestrel")
                           .AddPrometheusExporter();
                });

            builder.Services.AddControllers();
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSwaggerGen();

            var app = builder.Build();

            app.MapPrometheusScrapingEndpoint();

            // Исправленный endpoint для метрик
            app.MapGet("/metrics/current", async (HttpContext context) =>
            {
                try
                {
                    var metricsUrl = $"http://localhost:8080/metrics";
                    var response = await new HttpClient().GetStringAsync(metricsUrl);
                    var lines = response.Split('\n');

                    // Сбор статистики по эндпоинтам
                    var requestStats = lines
                        .Where(l => l.Contains("http_server_request_duration_seconds_count") && !l.StartsWith("#"))
                        .Select(line =>
                        {
                            try
                            {
                                // Правильное извлечение значения (последний элемент перед timestamp)
                                var parts = line.Split(' ');
                                var count = parts.Length >= 2 ? parts[parts.Length - 2] : "0"; // предпоследний элемент

                                var route = "unknown";
                                var method = "GET";
                                var statusCode = "200";

                                // Парсинг меток
                                if (line.Contains("http_route="))
                                {
                                    var routeStart = line.IndexOf("http_route=\"") + 12;
                                    var routeEnd = line.IndexOf("\"", routeStart);
                                    route = line.Substring(routeStart, routeEnd - routeStart);
                                }

                                if (line.Contains("http_request_method="))
                                {
                                    var methodStart = line.IndexOf("http_request_method=\"") + 20;
                                    var methodEnd = line.IndexOf("\"", methodStart);
                                    method = line.Substring(methodStart, methodEnd - methodStart);
                                }

                                if (line.Contains("http_response_status_code="))
                                {
                                    var codeStart = line.IndexOf("http_response_status_code=\"") + 27;
                                    var codeEnd = line.IndexOf("\"", codeStart);
                                    statusCode = line.Substring(codeStart, codeEnd - codeStart);
                                }

                                // Поиск суммы длительностей для этого же эндпоинта
                                var sumLine = lines.FirstOrDefault(l =>
                                    l.Contains("http_server_request_duration_seconds_sum") &&
                                    l.Contains($"http_route=\"{route}\"") &&
                                    (string.IsNullOrEmpty(method) || l.Contains($"http_request_method=\"{method}\"")) &&
                                    !l.StartsWith("#"));

                                var totalDuration = "0";
                                if (!string.IsNullOrEmpty(sumLine))
                                {
                                    var sumParts = sumLine.Split(' ');
                                    totalDuration = sumParts.Length >= 2 ? sumParts[sumParts.Length - 2] : "0";
                                }

                                var avgDuration = "0";

                                if (double.TryParse(totalDuration, out double totalDur) &&
                                    double.TryParse(count, out double callCount) &&
                                    callCount > 0)
                                {
                                    avgDuration = (totalDur / callCount).ToString("F3");
                                }

                                return new
                                {
                                    endpoint = string.IsNullOrEmpty(route) ? "/" : route,
                                    method = method,
                                    status_code = statusCode,
                                    total_calls = count,
                                    total_duration_seconds = totalDuration,
                                    avg_duration_seconds = avgDuration
                                };
                            }
                            catch (Exception ex)
                            {
                                // Логируем ошибку парсинга, но не прерываем выполнение
                                Console.WriteLine($"Error parsing metric line: {line}, Error: {ex.Message}");
                                return null;
                            }
                        })
                        .Where(x => x != null && x.endpoint != "unknown")
                        .ToList();

                    // Сбор информации о соединениях
                    var activeConnectionsLine = lines
                        .FirstOrDefault(l => l.Contains("kestrel_active_connections") && !l.StartsWith("#"));
                    var activeConnections = activeConnectionsLine?.Split(' ').Length >= 2 ?
                        activeConnectionsLine.Split(' ')[activeConnectionsLine.Split(' ').Length - 2] : "0";

                    var queuedConnectionsLine = lines
                        .FirstOrDefault(l => l.Contains("kestrel_queued_connections") && !l.StartsWith("#"));
                    var queuedConnections = queuedConnectionsLine?.Split(' ').Length >= 2 ?
                        queuedConnectionsLine.Split(' ')[queuedConnectionsLine.Split(' ').Length - 2] : "0";

                    var activeRequestsLine = lines
                        .FirstOrDefault(l => l.Contains("http_server_active_requests") && !l.StartsWith("#"));
                    var activeRequests = activeRequestsLine?.Split(' ').Length >= 2 ?
                        activeRequestsLine.Split(' ')[activeRequestsLine.Split(' ').Length - 2] : "0";

                    // Статистика роутинга (исправленный парсинг)
                    var routingStats = lines
                        .Where(l => l.Contains("aspnetcore_routing_match_attempts_total") && !l.StartsWith("#"))
                        .Select(line =>
                        {
                            try
                            {
                                var parts = line.Split(' ');
                                var count = parts.Length >= 2 ? parts[parts.Length - 2] : "0";

                                var status = "success";
                                var route = "unknown";

                                if (line.Contains("aspnetcore_routing_match_status="))
                                {
                                    var statusStart = line.IndexOf("aspnetcore_routing_match_status=\"") + 32;
                                    var statusEnd = line.IndexOf("\"", statusStart);
                                    status = line.Substring(statusStart, statusEnd - statusStart);
                                }

                                if (line.Contains("http_route="))
                                {
                                    var routeStart = line.IndexOf("http_route=\"") + 12;
                                    var routeEnd = line.IndexOf("\"", routeStart);
                                    route = line.Substring(routeStart, routeEnd - routeStart);
                                }

                                return new
                                {
                                    route = string.IsNullOrEmpty(route) ? "unknown" : route,
                                    match_status = status,
                                    attempts = count
                                };
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"Error parsing routing line: {line}, Error: {ex.Message}");
                                return null;
                            }
                        })
                        .Where(x => x != null)
                        .ToList();

                    var totalRequests = routingStats.Sum(x => int.TryParse(x.attempts, out int attempts) ? attempts : 0);
                    var failedRoutes = routingStats
                        .Where(x => x.match_status == "failure")
                        .Sum(x => int.TryParse(x.attempts, out int attempts) ? attempts : 0);

                    // Расчет общей статистики
                    var totalCalls = requestStats.Sum(x => int.TryParse(x.total_calls, out int calls) ? calls : 0);
                    var totalDuration = requestStats.Sum(x => double.TryParse(x.total_duration_seconds, out double dur) ? dur : 0);
                    var overallAvgDuration = totalCalls > 0 ? (totalDuration / totalCalls).ToString("F3") : "0";

                    return Results.Json(new
                    {
                        timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        server_status = new
                        {
                            active_connections = activeConnections,
                            queued_connections = queuedConnections,
                            active_requests = activeRequests,
                            total_requests_processed = totalRequests,
                            failed_routes = failedRoutes
                        },
                        performance_summary = new
                        {
                            total_endpoint_calls = totalCalls,
                            total_duration_seconds = totalDuration.ToString("F3"),
                            average_duration_seconds = overallAvgDuration
                        },
                        endpoints = requestStats,
                        //routing = new
                        //{
                        //    total_attempts = totalRequests,
                        //    failed_matches = failedRoutes,
                        //    success_rate = totalRequests > 0 ? ((totalRequests - failedRoutes) / (double)totalRequests).ToString("P2") : "0%",
                        //    details = routingStats
                        //},
                        health = new
                        {
                            status = "healthy",
                            metrics_available = requestStats.Count > 0,
                            connections_ok = int.Parse(activeConnections) < 50,
                            queue_ok = int.Parse(queuedConnections) == 0
                        }
                    },
                    new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                    });
                }
                catch (Exception ex)
                {
                    return Results.Json(
                        new
                        {
                            timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                            status = "error",
                            error = "Could not fetch or process metrics",
                            details = ex.Message,
                            inner_exception = ex.InnerException?.Message
                        },
                        statusCode: 500
                    );
                }
            }).WithTags("Monitoring").WithName("CurrentMetrics").WithDisplayName("Current Application Metrics");

            // Остальные endpoint'ы
            app.MapGet("/", () => new
            {
                message = "Monit API with Monitoring",
                version = "1.0",
                timestamp = DateTime.UtcNow
            });

            app.MapGet("/health", () => new { status = "healthy", timestamp = DateTime.UtcNow });

            app.MapGet("/users", () =>
            {
                Thread.Sleep(Random.Shared.Next(50, 200));
                return new { users = new[] { "John", "Jane", "Bob" } };
            });

            app.MapGet("/products", () =>
            {
                Thread.Sleep(Random.Shared.Next(30, 150));
                return new { products = new[] { "Laptop", "Phone", "Tablet" } };
            });

            app.MapPost("/orders", () =>
            {
                Thread.Sleep(Random.Shared.Next(100, 300));
                return new { orderId = Guid.NewGuid(), status = "created" };
            });

            if (app.Environment.IsDevelopment())
             {
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            app.UseHttpsRedirection();
            app.UseAuthorization();
            app.MapControllers();

            app.Run();
        }
    }
}