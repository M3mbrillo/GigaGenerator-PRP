using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

class Program
{
    // Config
    static string PostgresConnectionString = "Host=localhost;Username=root;Password=123456;Database=gigapseudorandompermutationdirect;Pooling=true;Maximum Pool Size=50";
    
    static string TableName = "series_codes";
    
    static string Alphabet = "0123456789QWERTYUIOPASDFGHJKLZXCVBNM"; // customize
    
    static int OutputLength = 16; // desired length: 12..18 in tu caso

    private const string GTIN = "GS07894900010015";
    static byte[] AesKey = Encoding.UTF8.GetBytes(GTIN); // 16 bytes (128-bit). Cambiar por seed seguro.
    
    static int BatchSize = 2000; // filas por batch insert (tuneable)
    static int TasksCount = 8; // numero de hilos paralelos
    static long PerTaskCount = 1_000_000; // cada task genera ~1 millón
    static bool ThrowOnCollision = true; // si true lanza excepción al detectar colisión

    static int from = 8_000_000;
    
    static async Task<int> Main(string[] args)
    {
        Console.WriteLine($"Inicio: tasks={TasksCount}, porTask={PerTaskCount}, batchSize={BatchSize}");

        // Ejemplo: crear tabla si no existe (lo puedes ejecutar por separado)
        await EnsureTableExists();

        var tasks = new List<Task>();
        var cts = new CancellationTokenSource();

        for (int t = 0; t < TasksCount; t++)
        {
            long startIndex = from + t * PerTaskCount; // cada task comienza en distinto offset
            tasks.Add(Task.Run(() => WorkerLoop(t, startIndex, PerTaskCount, cts.Token)));
        }

        Console.CancelKeyPress += (s, e) =>
        {
            Console.WriteLine("Cancel requested...");
            cts.Cancel();
            e.Cancel = true;
        };

        await Task.WhenAll(tasks);
        Console.WriteLine("Todos los workers terminaron.");
        return 0;
    }

    static async Task WorkerLoop(int workerId, long startIndex, long count, CancellationToken ct)
    {
        try
        {
            using var conn = new NpgsqlConnection(PostgresConnectionString);
            await conn.OpenAsync(ct);

            // Reusable AES encryptor per worker (thread-safe since only used by this worker)
            using var aes = Aes.Create();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            aes.Key = AesKey;

            using var encryptor = aes.CreateEncryptor();

            var batch = new List<(long idx, string code)>(BatchSize);
            long generated = 0;
            long idx = startIndex;

            while (generated < count && !ct.IsCancellationRequested)
            {
                batch.Clear();
                for (int i = 0; i < BatchSize && generated < count; i++)
                {
                    var code = GenerateCodeAes(idx, encryptor, Alphabet, OutputLength);
                    batch.Add((idx, code));
                    idx++;
                    generated++;
                }

                // Insert batch
                int inserted = await InsertBatch(conn, batch, ct);

                if (inserted < batch.Count)
                {
                    int conflicts = batch.Count - inserted;
                    string msg = $"Worker {workerId}: conflicts detected in batch starting index {batch[0].idx} -> conflicts={conflicts}";
                    Console.WriteLine(msg);

                    if (ThrowOnCollision)
                    {
                        // Para detectar exactamente cuál colisionó intentamos insertar uno por uno (más lento)
                        // y lanzamos la excepción cuando obtengamos el Postgres unique violation.
                        for (int i = 0; i < batch.Count; i++)
                        {
                            try
                            {
                                await InsertSingle(conn, batch[i].idx, batch[i].code, ct);
                            }
                            catch (PostgresException pex) when (pex.SqlState == "23505")
                            {
                                // Unique violation - saltamos o relanzamos según preferencia
                                throw new Exception($"Unique collision detected worker {workerId} at index {batch[i].idx} code={batch[i].code}", pex);
                            }
                        }
                        // si llegamos acá y no se lanzó excepción, algo raro: logueamos.
                        Console.WriteLine($"Worker {workerId}: conflicts detected but no unique-violation exception thrown when re-checking.");
                    }
                    else
                    {
                        // No se lanza, solo lo informamos.
                        Console.WriteLine($"Worker {workerId}: {conflicts} collisions skipped (ON CONFLICT DO NOTHING mode).");
                    }
                }

                if (generated % (BatchSize * 10) == 0)
                {
                    Console.WriteLine($"Worker {workerId} progreso: {generated}/{count} (idx now {idx})");
                }
            }

            Console.WriteLine($"Worker {workerId} finalizó. Generados={generated}");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"Worker {workerId} cancelado.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Worker {workerId} ERROR: {ex}");
            throw;
        }
    }

    // Inserta un batch usando un multi-row INSERT con ON CONFLICT DO NOTHING y devuelve filas afectadas
    static async Task<int> InsertBatch(NpgsqlConnection conn, List<(long idx, string code)> batch, CancellationToken ct)
    {
        if (batch.Count == 0) return 0;

        // Construir query parametrizado: INSERT INTO table (index, code) VALUES (@p0_idx,@p0_code),(@p1_idx,@p1_code) ...
        var sb = new StringBuilder();
        sb.Append($"INSERT INTO {TableName} (gen_index, code) VALUES ");

        var cmd = conn.CreateCommand();
        for (int i = 0; i < batch.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"(@p{i}_idx, @p{i}_code)");
            cmd.Parameters.AddWithValue($"p{i}_idx", batch[i].idx);
            cmd.Parameters.AddWithValue($"p{i}_code", batch[i].code);
        }

        sb.Append(" ON CONFLICT (code) DO NOTHING;");

        cmd.CommandText = sb.ToString();
        cmd.CommandTimeout = 60;

        int affected = await cmd.ExecuteNonQueryAsync(ct);
        return affected;
    }

    // Inserta una fila individual y lanza si hay unique violation
    static async Task InsertSingle(NpgsqlConnection conn, long idx, string code, CancellationToken ct)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = $"INSERT INTO {TableName} (gen_index, code) VALUES (@idx, @code);";
        cmd.Parameters.AddWithValue("idx", idx);
        cmd.Parameters.AddWithValue("code", code);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Genera el código codificando el bloque AES en la base del alfabeto
    static string GenerateCodeAes(long counter, ICryptoTransform encryptor, string alphabet, int length)
    {
        // Input: 16 bytes block, ponemos counter en little endian en los primeros 8 bytes
        Span<byte> input = stackalloc byte[16];
        BitConverter.TryWriteBytes(input, (ulong)counter); // writes 8 bytes little-endian
        // resto de bytes = 0

        byte[] outBuf = new byte[16];
        // TransformBlock/TransformFinalBlock: como usamos ECB y no hay padding, TransformBlock es suficiente
        // Pero ICryptoTransform.TransformBlock requiere arrays, no Span => usamos array-copy
        byte[] inBuf = input.ToArray();
        encryptor.TransformBlock(inBuf, 0, 16, outBuf, 0);

        // Convertir bloque (big-endian) a BigInteger non-negative
        // ICryptoTransform usó bytes tal cual; interpretamos como big-endian unsigned:
        var big = new BigInteger(outBuf, isUnsigned: true, isBigEndian: true);

        // Convertir a base |alphabet| y generar exactly 'length' chars (si big pequeño, rellenamos con alphabet[0])
        var baseN = (BigInteger)alphabet.Length;
        var chars = new char[length];
        for (int i = length - 1; i >= 0; i--)
        {
            if (big == 0)
            {
                chars[i] = alphabet[0];
            }
            else
            {
                var divRem = BigInteger.DivRem(big, baseN, out BigInteger rem);
                chars[i] = alphabet[(int)rem];
                big = divRem;
            }
        }
        return new string(chars);
    }

    static async Task EnsureTableExists()
    {
        using var conn = new NpgsqlConnection(PostgresConnectionString);
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
CREATE TABLE IF NOT EXISTS {TableName} (
    id BIGSERIAL PRIMARY KEY,
    gen_index BIGINT NOT NULL,
    code TEXT NOT NULL,
    created_at TIMESTAMP WITH TIME ZONE DEFAULT now()
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_{TableName}_code ON {TableName} (code);
CREATE INDEX IF NOT EXISTS ix_{TableName}_gen_index ON {TableName} (gen_index);
";
        await cmd.ExecuteNonQueryAsync();
    }
}
