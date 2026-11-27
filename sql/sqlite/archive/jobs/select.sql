SELECT id,kind,params,state,stage,priority,progress,cancel,
result,error,created_ns,started_ns,finished_ns
FROM jobs ORDER BY created_ns ASC, rowid ASC
